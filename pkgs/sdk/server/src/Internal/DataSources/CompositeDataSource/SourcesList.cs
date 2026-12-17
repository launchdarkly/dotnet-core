using System;
using System.Collections.Generic;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    /// <summary>
    /// Helper class for <see cref="CompositeSource"/> to manage iterating on data sources
    /// and removing them on the fly.
    /// </summary>
    /// <typeparam name="T">the element type</typeparam>
    internal sealed class SourcesList<T>
    {
        private List<T> _list;
        private readonly bool _circular;
        private int _pos;

        /// <summary>
        /// Creates a new <see cref="SourcesList{T}"/>.
        /// </summary>
        /// <param name="circular">whether to loop off the end of the list back to the start</param>
        /// <param name="initialList">optional initial contents</param>
        public SourcesList(bool circular, IEnumerable<T> initialList = null)
        {
            _list = initialList == null ? new List<T>() : new List<T>(initialList);
            _circular = circular;
            _pos = 0;
        }

        /// <summary>
        /// Returns the current head element and then advances the internal position.
        /// If the list is empty or the position is past the end of the list, returns
        /// <c>default(T)</c>.
        /// </summary>
        /// <returns>the current head element, or <c>default(T)</c> if none</returns>
        public T Next()
        {
            if (_list.Count <= 0 || _pos >= _list.Count)
            {
                return default(T);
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

        /// <summary>
        /// Returns the first element from the current head onward that matches the predicate, and moves the
        /// head to just after it. A circular list wraps around to the start, so every element is considered
        /// once. If no element matches, returns <c>default(T)</c> and leaves the head where it was.
        /// </summary>
        /// <param name="eligible">the predicate an element must match to be returned</param>
        /// <returns>the first matching element, or <c>default(T)</c> if none</returns>
        public T Next(Predicate<T> eligible)
        {
            var count = _list.Count;
            for (var i = 0; i < count; i++)
            {
                var index = _pos + i;
                if (index >= count)
                {
                    if (!_circular)
                    {
                        break;
                    }
                    index -= count;
                }

                var candidate = _list[index];
                if (eligible(candidate))
                {
                    _pos = _circular ? (index + 1) % count : index + 1;
                    return candidate;
                }
            }

            return default(T);
        }

        /// <summary>
        /// Gets the element at the given position, 0-indexed.
        /// </summary>
        public T this[int index] => _list[index];

        /// <summary>
        /// Replaces all elements with the provided list and resets the position to the start.
        /// </summary>
        /// <param name="input">the new list contents</param>
        public void Replace(IEnumerable<T> input)
        {
            if (input is null) throw new ArgumentNullException(nameof(input));

            _list = new List<T>(input);
            _pos = 0;
        }

        /// <summary>
        /// Removes the provided element from the list. If the removed element was the head,
        /// head moves to the next element. The head may be undefined if the list is empty
        /// after removal.
        /// </summary>
        /// <param name="element">the element to remove</param>
        /// <returns><c>true</c> if the element was removed</returns>
        public bool Remove(T element)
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
        public int IndexOf(T element)
        {
            return _list.IndexOf(element);
        }

        /// <summary>
        /// Removes every element that matches the predicate, adjusting the head position so it
        /// continues to point at whichever element followed the previous head. Returns the number
        /// of elements removed.
        /// </summary>
        public int RemoveAll(Predicate<T> match)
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
        /// Reset the head position to the start of the list.
        /// </summary>
        public void Reset()
        {
            _pos = 0;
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
