using System;
using System.Collections.Generic;
using System.Linq;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    /// <summary>
    /// Helper class for <see cref="CompositeSource"/> to manage iterating on data sources
    /// and removing them on the fly.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A list that is given a <see cref="ParkPolicy"/> can park an entry: the entry stays in the list, but
    /// <see cref="Next"/> skips it until its park delay has passed.
    /// </para>
    /// <para>
    /// Such a list also hands out idle entries, which are not in the list. An idle entry provides no data.
    /// Its action applier waits and then has the composite ask for the next entry again. <see cref="Next"/>
    /// returns one after each park, for the delay before the next start, and one while every entry is
    /// parked, for the wait until the first of them may be used again.
    /// </para>
    /// <para>
    /// The list is not thread-safe. The composite that owns it guards it with its own lock.
    /// </para>
    /// </remarks>
    internal sealed class SourcesList
    {
        private List<CompositeEntry> _list;
        private readonly bool _circular;
        private int _pos;

        // How entries are parked, or null if they never are.
        private readonly ParkPolicy _parkPolicy;

        // Creates the idle entries that Next returns. Null without a park policy.
        private readonly IdleEntryFactory _idleEntryFactory;

        // True from when an entry is parked until Next has returned the idle entry for the delay that
        // follows a park.
        private bool _failoverDelayOwed;

        /// <summary>
        /// Creates a new <see cref="SourcesList"/>.
        /// </summary>
        /// <param name="circular">whether to loop off the end of the list back to the start</param>
        /// <param name="initialList">optional initial contents</param>
        /// <param name="parkPolicy">how to park entries, or null if entries are never parked</param>
        /// <param name="idleEntryFactory">creates the idle entries that <see cref="Next"/> returns; given if
        /// and only if a park policy is given</param>
        /// <exception cref="ArgumentException">if a park policy is given without an idle entry factory or the
        /// reverse, or for a list that is not circular</exception>
        public SourcesList(bool circular, IEnumerable<CompositeEntry> initialList = null,
            ParkPolicy parkPolicy = null, IdleEntryFactory idleEntryFactory = null)
        {
            if ((parkPolicy is null) != (idleEntryFactory is null))
            {
                throw new ArgumentException("A park policy and an idle entry factory must be given together.");
            }

            // A parked entry is used again once its park ends, which means going back to it. A list that is
            // not circular never goes back.
            if (parkPolicy != null && !circular)
            {
                throw new ArgumentException("A list that parks its entries must be circular.");
            }

            _list = initialList == null ? new List<CompositeEntry>() : new List<CompositeEntry>(initialList);
            _circular = circular;
            _pos = 0;
            _parkPolicy = parkPolicy;
            _idleEntryFactory = idleEntryFactory;
        }

        /// <summary>
        /// Creates a new <see cref="SourcesList"/> with an entry for each tuple of factories.
        /// </summary>
        /// <param name="circular">whether to loop off the end of the list back to the start</param>
        /// <param name="factoryTuples">the ordered source factories, action applier factories and entry kinds</param>
        /// <param name="parkPolicy">how to park entries, or null if entries are never parked</param>
        /// <param name="idleEntryFactory">creates the idle entries that <see cref="Next"/> returns; given if
        /// and only if a park policy is given</param>
        public SourcesList(bool circular,
            IEnumerable<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>
                factoryTuples,
            ParkPolicy parkPolicy = null, IdleEntryFactory idleEntryFactory = null)
            : this(circular,
                factoryTuples.Select(t => new CompositeEntry(t.Factory, t.ActionApplierFactory, t.Kind)),
                parkPolicy, idleEntryFactory)
        {
        }

        /// <summary>
        /// Returns the entry to use next and moves the head to just after it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Without a park policy, that is the element at the head, or null if the list is empty or the head
        /// is past the end.
        /// </para>
        /// <para>
        /// With a park policy, the first call after a park returns an idle entry that waits out the delay
        /// between a park and the next start. Otherwise it is the first element from the head onward that is
        /// not parked, wrapping around to the start. If every element is parked, it is an idle entry that
        /// waits for the first of them to become usable, and the head moves to the start, so that the call
        /// after that wait returns the most preferred usable element. It is null only when the list is
        /// empty.
        /// </para>
        /// </remarks>
        /// <returns>the next entry, an idle entry, or null if there is none</returns>
        public CompositeEntry Next()
        {
            if (_parkPolicy is null)
            {
                if (_list.Count <= 0 || _pos >= _list.Count)
                {
                    return null;
                }

                var result = _list[_pos];
                if (_circular)
                {
                    _pos = (_pos + 1) % _list.Count;
                }
                else
                {
                    _pos += 1;
                }

                return result;
            }

            if (_failoverDelayOwed)
            {
                _failoverDelayOwed = false;
                return IdleEntry(_parkPolicy.NextFailoverDelay(), false);
            }

            // The clock is read once, so that an entry cannot stop being parked between the two checks.
            var now = _parkPolicy.Now;
            var entry = NextEligible(now);
            if (entry != null)
            {
                return entry;
            }

            var wait = TimeUntilEarliestUnpark(now);
            if (wait is null)
            {
                return null;
            }

            _pos = 0;
            return IdleEntry(wait.Value, true);
        }

        private CompositeEntry IdleEntry(TimeSpan wait, bool everyEntryIsParked)
        {
            var (factory, actionApplierFactory) = _idleEntryFactory(wait, everyEntryIsParked);
            return new CompositeEntry(factory, actionApplierFactory);
        }

        // Returns the first element from the head onward that is not parked, and moves the head to just after
        // it. The search wraps around to the start, so every element is considered once. If there is none,
        // returns null and leaves the head where it was. A list that parks its entries is circular.
        private CompositeEntry NextEligible(TimeSpan now)
        {
            var count = _list.Count;
            for (var i = 0; i < count; i++)
            {
                var index = (_pos + i) % count;
                var candidate = _list[index];
                if (IsEligible(candidate, now))
                {
                    _pos = (index + 1) % count;
                    return candidate;
                }
            }

            return null;
        }

        // Returns whether an entry is not parked. An entry whose park delay has passed stops being parked
        // here, when that is first observed.
        private static bool IsEligible(CompositeEntry entry, TimeSpan now)
        {
            if (entry.UnparkTime is null)
            {
                return true;
            }
            if (now < entry.UnparkTime.Value)
            {
                return false;
            }

            entry.UnparkTime = null;
            return true;
        }

        /// <summary>
        /// Returns whether <see cref="Park"/> would park the entry: the list has a park policy and the entry
        /// is in the list. An idle entry and a removed entry cannot be parked.
        /// </summary>
        public bool CanPark(CompositeEntry entry) =>
            _parkPolicy != null && entry != null && _list.IndexOf(entry) >= 0;

        /// <summary>
        /// Parks an entry: <see cref="Next"/> skips it until its park delay has passed. Each park in a row
        /// is longer than the last, until <see cref="ResetParkCount"/> is called for the entry. The next
        /// call to <see cref="Next"/> returns an idle entry for the delay that follows a park.
        /// </summary>
        /// <param name="entry">the entry to park</param>
        /// <returns>the park delay, or null if the entry cannot be parked</returns>
        public TimeSpan? Park(CompositeEntry entry)
        {
            if (!CanPark(entry))
            {
                return null;
            }

            entry.ParkCount++;
            var delay = _parkPolicy.ParkDelay(entry.ParkCount);
            entry.UnparkTime = _parkPolicy.Now + delay;
            _failoverDelayOwed = true;
            return delay;
        }

        /// <summary>
        /// Makes the next park of an entry the first in a row again. Does nothing for an entry that is not
        /// in the list.
        /// </summary>
        public void ResetParkCount(CompositeEntry entry)
        {
            if (entry != null && _list.IndexOf(entry) >= 0)
            {
                entry.ParkCount = 0;
            }
        }

        /// <summary>
        /// Returns whether the list has an element other than the given one that is not parked.
        /// </summary>
        public bool HasOtherEligible(CompositeEntry current)
        {
            var now = _parkPolicy?.Now;
            return _list.Any(e => e != current && (now is null || IsEligible(e, now.Value)));
        }

        /// <summary>
        /// Returns whether an element before the given one in the list is not parked. Every element is
        /// before an entry that is not in the list.
        /// </summary>
        public bool HasMorePreferredEligible(CompositeEntry current)
        {
            var currentIndex = current is null ? -1 : _list.IndexOf(current);
            var end = currentIndex < 0 ? _list.Count : currentIndex;
            var now = _parkPolicy?.Now;
            for (var i = 0; i < end; i++)
            {
                if (now is null || IsEligible(_list[i], now.Value))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns how long it is until the first parked element may be used again, or null if no element is
        /// parked. An element whose park delay has passed is not parked, even if that has not been observed
        /// yet.
        /// </summary>
        public TimeSpan? TimeUntilEarliestUnpark() =>
            _parkPolicy is null ? (TimeSpan?)null : TimeUntilEarliestUnpark(_parkPolicy.Now);

        private TimeSpan? TimeUntilEarliestUnpark(TimeSpan now)
        {
            TimeSpan? earliest = null;
            foreach (var entry in _list)
            {
                var unparkTime = entry.UnparkTime;
                if (unparkTime.HasValue && now < unparkTime.Value &&
                    (earliest is null || unparkTime.Value < earliest.Value))
                {
                    earliest = unparkTime;
                }
            }

            return earliest - now;
        }

        /// <summary>
        /// Replaces all elements with the provided list and resets the position to the start.
        /// </summary>
        /// <param name="input">the new list contents</param>
        public void Replace(IEnumerable<CompositeEntry> input)
        {
            if (input is null) throw new ArgumentNullException(nameof(input));
            _list = new List<CompositeEntry>(input);
            _pos = 0;
        }

        /// <summary>
        /// Removes the provided element from the list. If the removed element was the head,
        /// head moves to the next element. The head may be undefined if the list is empty
        /// after removal.
        /// </summary>
        /// <param name="element">the element to remove</param>
        /// <returns><c>true</c> if the element was removed</returns>
        public bool Remove(CompositeEntry element)
        {
            var index = _list.IndexOf(element);
            if (index < 0)
            {
                return false;
            }

            _list.RemoveAt(index);

            if (_list.Count > 0)
            {
                // if removed item was before head, adjust head
                if (index < _pos)
                {
                    _pos -= 1;
                }

                if (_circular && _pos > _list.Count - 1)
                {
                    _pos = 0;
                }
            }
            else
            {
                _pos = 0;
            }

            return true;
        }

        /// <summary>
        /// Returns the zero-based index of the first occurrence of the specified element in the list.
        /// </summary>
        /// <param name="element">the element to locate</param>
        /// <returns>the zero-based index of the element, or -1 if not found</returns>
        public int IndexOf(CompositeEntry element)
        {
            return _list.IndexOf(element);
        }

        /// <summary>
        /// Removes every element that matches the predicate, adjusting the head position so it
        /// continues to point at whichever element followed the previous head. Returns the number
        /// of elements removed.
        /// </summary>
        public int RemoveAll(Predicate<CompositeEntry> match)
        {
            if (match is null) return 0;

            // Walk back-to-front so a removal never shifts an unvisited index. Adjust _pos as we go
            // by mirroring SourcesList.Remove's "if removed index is before head, head moves left".
            var removed = 0;
            for (var i = _list.Count - 1; i >= 0; i--)
            {
                if (!match(_list[i])) continue;
                _list.RemoveAt(i);
                removed++;
                if (i < _pos)
                {
                    _pos -= 1;
                }
            }

            if (_list.Count == 0)
            {
                _pos = 0;
            }
            else if (_circular && _pos > _list.Count - 1)
            {
                _pos = 0;
            }

            return removed;
        }

        /// <summary>
        /// Reset the head position to the start of the list. A move to the start is not made to wait for
        /// the delay that follows a park.
        /// </summary>
        public void Reset()
        {
            _pos = 0;
            _failoverDelayOwed = false;
        }

        /// <summary>
        /// Gets the current head position in the list, 0-indexed.
        /// </summary>
        public int Pos => _pos;

        /// <summary>
        /// Gets the current length of the list.
        /// </summary>
        public int Length => _list.Count;

        /// <summary>
        /// Clears the list and resets the head position.
        /// </summary>
        public void Clear()
        {
            _list.Clear();
            _pos = 0;
        }
    }
}
