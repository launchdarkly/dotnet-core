using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace LaunchDarkly.Sdk.Server.Internal.DataSources
{
    public class SourcesListTest
    {
        // Entries are compared by reference, so each name stands for one entry.
        private readonly Dictionary<string, CompositeEntry> _entries = new Dictionary<string, CompositeEntry>();

        private CompositeEntry Entry(string name)
        {
            if (!_entries.TryGetValue(name, out var entry))
            {
                entry = new CompositeEntry(null, null, CompositeEntryKind.FDv2);
                _entries[name] = entry;
            }
            return entry;
        }

        private IEnumerable<CompositeEntry> Entries(params string[] names) => names.Select(Entry).ToList();

        // The name of an entry made by Entry, or null for null.
        private string Name(CompositeEntry entry) =>
            entry is null ? null : _entries.First(pair => pair.Value == entry).Key;

        [Fact]
        public void ReplaceIsWellBehaved()
        {
            var underTest = new SourcesList(true, Entries("1", "2", "3"));

            Assert.Equal("1", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));

            underTest.Replace(Entries("4", "5", "6"));

            Assert.Equal("4", Name(underTest.Next()));
            Assert.Equal("5", Name(underTest.Next()));
            Assert.Equal("6", Name(underTest.Next()));
            Assert.Equal("4", Name(underTest.Next()));
            Assert.Equal("5", Name(underTest.Next()));
        }

        [Fact]
        public void CyclesCorrectlyAfterReplacingNonEmptyList()
        {
            var underTest = new SourcesList(true, Entries("1", "2", "3"));

            // initial cycling
            Assert.Equal("1", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));

            // remove head while list is non-empty
            Assert.True(underTest.Remove(Entry("1")));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));

            // remove tail
            Assert.True(underTest.Remove(Entry("3")));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));

            // remove last element
            Assert.True(underTest.Remove(Entry("2")));
            Assert.Null(underTest.Next());
            Assert.Null(underTest.Next());
            Assert.Null(underTest.Next());

            // replace after list has become empty
            underTest.Replace(Entries("4", "5", "6"));

            Assert.Equal("4", Name(underTest.Next()));
            Assert.Equal("5", Name(underTest.Next()));
            Assert.Equal("6", Name(underTest.Next()));

            // remove head of non-empty list
            Assert.True(underTest.Remove(Entry("4")));
            Assert.Equal("5", Name(underTest.Next()));
            Assert.Equal("6", Name(underTest.Next()));
            Assert.Equal("5", Name(underTest.Next()));
            Assert.Equal("6", Name(underTest.Next()));

            // remove tail of non-empty list
            Assert.True(underTest.Remove(Entry("6")));
            Assert.Equal("5", Name(underTest.Next()));
            Assert.Equal("5", Name(underTest.Next()));

            // remove last element
            Assert.True(underTest.Remove(Entry("5")));
            Assert.Null(underTest.Next());
            Assert.Null(underTest.Next());
        }

        [Fact]
        public void CyclesCorrectlyAfterReplacingEmptyList()
        {
            var underTest = new SourcesList(true, new List<CompositeEntry>());

            underTest.Replace(Entries("1", "2", "3"));

            Assert.Equal("1", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));

            Assert.True(underTest.Remove(Entry("1")));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));

            Assert.True(underTest.Remove(Entry("3")));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));

            Assert.True(underTest.Remove(Entry("2")));
            Assert.Null(underTest.Next());
            Assert.Null(underTest.Next());
        }

        [Fact]
        public void RemovingHeadIsWellBehavedAtStart()
        {
            var underTest = new SourcesList(true, Entries("1", "2", "3"));

            // head is currently pointing at "1"
            Assert.True(underTest.Remove(Entry("1")));

            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));
        }

        [Fact]
        public void RemovingHeadIsWellBehavedInMiddle()
        {
            var underTest = new SourcesList(true, Entries("1", "2", "3"));

            Assert.Equal("1", Name(underTest.Next())); // head now pointing to "2"

            Assert.True(underTest.Remove(Entry("2")));

            Assert.Equal("3", Name(underTest.Next()));
            Assert.Equal("1", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));
        }

        [Fact]
        public void RemovingHeadIsWellBehavedAtEnd()
        {
            var underTest = new SourcesList(true, Entries("1", "2", "3"));

            Assert.Equal("1", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next())); // head now pointing to "3"

            Assert.True(underTest.Remove(Entry("3")));

            Assert.Equal("1", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("1", Name(underTest.Next()));
        }

        [Fact]
        public void RemovingExistingReturnsTrue()
        {
            var underTest = new SourcesList(true, Entries("1"));

            Assert.True(underTest.Remove(Entry("1")));
            Assert.Null(underTest.Next());
        }

        [Fact]
        public void RemovingNonexistentReturnsFalse()
        {
            var underTest = new SourcesList(true, new List<CompositeEntry>());

            Assert.False(underTest.Remove(Entry("1")));
            Assert.Null(underTest.Next());
        }

        [Fact]
        public void SingleElementRemovedAndNextCalled()
        {
            var underTest = new SourcesList(true, Entries("1"));

            Assert.True(underTest.Remove(Entry("1")));
            Assert.Null(underTest.Next());
        }

        [Fact]
        public void NonCircularListReturnsNullAfterConsumingAllElements()
        {
            var underTest = new SourcesList(false, Entries("1", "2", "3"));

            // Consume all elements
            Assert.Equal("1", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));

            // After consuming all elements, Next() should return null
            Assert.Null(underTest.Next());
            Assert.Null(underTest.Next());
        }

        [Fact]
        public void RemoveAllNullPredicateRemovesNothing()
        {
            var underTest = new SourcesList(false, Entries("1", "2", "3"));
            Assert.Equal(0, underTest.RemoveAll(null));
            Assert.Equal(3, underTest.Length);
            Assert.Equal("1", Name(underTest.Next()));
        }

        [Fact]
        public void RemoveAllOnEmptyListIsNoOp()
        {
            var underTest = new SourcesList(false);
            Assert.Equal(0, underTest.RemoveAll(_ => true));
            Assert.Equal(0, underTest.Length);
            Assert.Null(underTest.Next());
        }

        [Fact]
        public void RemoveAllPredicateMatchesNoneLeavesListIntact()
        {
            var underTest = new SourcesList(false, Entries("1", "2", "3"));
            Assert.Equal("1", Name(underTest.Next())); // head -> 1 (pos = 1 after Next)

            Assert.Equal(0, underTest.RemoveAll(e => Name(e) == "missing"));
            Assert.Equal(3, underTest.Length);

            // Head is unchanged: next yields the previous next ("2").
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));
        }

        [Fact]
        public void RemoveAllPredicateMatchesEverythingClearsListAndResetsHead()
        {
            var underTest = new SourcesList(true, Entries("1", "2", "3"));
            Assert.Equal("1", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));

            Assert.Equal(3, underTest.RemoveAll(_ => true));
            Assert.Equal(0, underTest.Length);
            Assert.Equal(0, underTest.Pos);
            Assert.Null(underTest.Next());
            Assert.Null(underTest.Next());
        }

        [Fact]
        public void RemoveAllPredicateMatchesOnlyEntriesBeforeHeadAdjustsPos()
        {
            // After consuming "1" and "2", head is at index 2 ("3"). Remove "1" and "2": list
            // becomes ["3"] and head must point at "3" (pos = 0) so the next Next() returns "3".
            var underTest = new SourcesList(false, Entries("1", "2", "3"));
            Assert.Equal("1", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));

            Assert.Equal(2, underTest.RemoveAll(e => Name(e) == "1" || Name(e) == "2"));
            Assert.Equal(1, underTest.Length);
            Assert.Equal(0, underTest.Pos);
            Assert.Equal("3", Name(underTest.Next()));
        }

        [Fact]
        public void RemoveAllPredicateMatchesOnlyEntriesAfterHeadLeavesPosUnchanged()
        {
            // Head at index 1 ("2"). Removing entries that all live at indices > pos must not
            // shift pos -- the next Next() should still return "2".
            var underTest = new SourcesList(false, Entries("1", "2", "3", "4"));
            Assert.Equal("1", Name(underTest.Next())); // pos = 1

            Assert.Equal(2, underTest.RemoveAll(e => Name(e) == "3" || Name(e) == "4"));
            Assert.Equal(2, underTest.Length);
            Assert.Equal(1, underTest.Pos);
            Assert.Equal("2", Name(underTest.Next()));
        }

        [Fact]
        public void RemoveAllPredicateMatchesHeadButNotPosIndex()
        {
            // Head at index 1 ("2"). Removing "2" itself: pos was 1; removed index 1 is NOT
            // before pos, so pos stays at 1, but the list shrinks so pos lands on the element
            // that used to be at index 2 ("3"). Subsequent Next() returns "3".
            var underTest = new SourcesList(false, Entries("1", "2", "3"));
            Assert.Equal("1", Name(underTest.Next())); // pos = 1, head -> "2"

            Assert.Equal(1, underTest.RemoveAll(e => Name(e) == "2"));
            Assert.Equal(2, underTest.Length);
            Assert.Equal("3", Name(underTest.Next()));
        }

        [Fact]
        public void RemoveAllCircularResetsPosWhenListShrinksBelowOldPos()
        {
            // Circular list, all positions consumed; pos has wrapped. After RemoveAll leaves a
            // single element, pos must be reset to 0 so Next() returns it.
            var underTest = new SourcesList(true, Entries("1", "2", "3", "4"));
            Assert.Equal("1", Name(underTest.Next()));
            Assert.Equal("2", Name(underTest.Next()));
            Assert.Equal("3", Name(underTest.Next()));
            Assert.Equal("4", Name(underTest.Next())); // circular: pos wraps back to 0

            Assert.Equal(3, underTest.RemoveAll(e => Name(e) != "2"));
            Assert.Equal(1, underTest.Length);
            Assert.Equal("2", Name(underTest.Next()));
        }

        [Fact]
        public void RemoveAllReturnsCountOfMatchedEntries()
        {
            var a = new[] { Entry("a1"), Entry("a2"), Entry("a3") };
            var underTest = new SourcesList(false, new[] { a[0], Entry("b"), a[1], Entry("c"), a[2] });
            Assert.Equal(3, underTest.RemoveAll(e => a.Contains(e)));
            Assert.Equal(2, underTest.Length);
            Assert.Equal("b", Name(underTest.Next()));
            Assert.Equal("c", Name(underTest.Next()));
        }

        [Fact]
        public void ListIsBuiltFromFactoryTuples()
        {
            SourceFactory first = sink => null;
            SourceFactory second = sink => null;
            var underTest = new SourcesList(false,
                new List<(SourceFactory Factory, ActionApplierFactory ActionApplierFactory, CompositeEntryKind Kind)>
                {
                    (first, null, CompositeEntryKind.FDv2),
                    (second, null, CompositeEntryKind.FDv1Fallback)
                });

            var entry = underTest.Next();
            Assert.Same(first, entry.Factory);
            Assert.Equal(CompositeEntryKind.FDv2, entry.Kind);
            entry = underTest.Next();
            Assert.Same(second, entry.Factory);
            Assert.Equal(CompositeEntryKind.FDv1Fallback, entry.Kind);
        }

        // A clock the test moves by hand.
        private sealed class ManualClock
        {
            public TimeSpan Now { get; set; } = TimeSpan.FromHours(1);
        }

        private static readonly SourceFactory IdleSourceFactory = sink => null;

        // A parking list whose first park lasts one minute, with no jitter.
        private SourcesList ParkingList(ManualClock clock, bool circular, params string[] names) =>
            new SourcesList(circular, Entries(names),
                new ParkPolicy(TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), TimeSpan.FromSeconds(1),
                    () => clock.Now, delay => delay),
                (IdleSourceFactory, null));

        private static bool IsIdleEntry(CompositeEntry entry) => entry != null && entry.Factory == IdleSourceFactory;

        [Fact]
        public void ParkPolicyAndIdleEntryMustBeGivenTogether()
        {
            Assert.Throws<ArgumentException>(() =>
                new SourcesList(true, Entries("a"), ParkPolicy.Default));
            Assert.Throws<ArgumentException>(() =>
                new SourcesList(true, Entries("a"), null, (IdleSourceFactory, null)));
        }

        [Fact]
        public void ListWithoutAParkPolicyDoesNotPark()
        {
            var underTest = new SourcesList(true, Entries("a", "b"));

            Assert.False(underTest.CanPark(Entry("a")));
            Assert.Null(underTest.Park(Entry("a")));
            Assert.Null(underTest.TimeUntilEarliestUnpark());
            Assert.Equal("a", Name(underTest.Next()));
            Assert.True(underTest.HasOtherEligible(Entry("a")));
        }

        [Fact]
        public void NextSkipsAParkedEntryAndWrapsAround()
        {
            var clock = new ManualClock();
            var underTest = ParkingList(clock, true, "a", "b", "c");

            Assert.Equal(TimeSpan.FromMinutes(1), underTest.Park(Entry("b")));

            Assert.Equal("a", Name(underTest.Next()));
            Assert.Equal("c", Name(underTest.Next()));
            Assert.Equal("a", Name(underTest.Next()));
        }

        [Fact]
        public void ParkedEntryIsReturnedAgainOnceItsParkDelayHasPassed()
        {
            var clock = new ManualClock();
            var underTest = ParkingList(clock, true, "a", "b");
            underTest.Park(Entry("a"));

            Assert.Equal("b", Name(underTest.Next()));
            Assert.Equal("b", Name(underTest.Next()));

            clock.Now += TimeSpan.FromMinutes(1);
            Assert.Equal("a", Name(underTest.Next()));
        }

        [Fact]
        public void NextReturnsTheIdleEntryWhileEveryEntryIsParked()
        {
            var clock = new ManualClock();
            var underTest = ParkingList(clock, true, "a", "b");
            underTest.Park(Entry("a"));
            underTest.Park(Entry("b"));

            var idle = underTest.Next();
            Assert.True(IsIdleEntry(idle));
            Assert.Null(idle.Kind);
            Assert.Same(idle, underTest.Next());

            // The idle entry is not in the list, so it cannot be parked or removed.
            Assert.False(underTest.CanPark(idle));
            Assert.Null(underTest.Park(idle));
            Assert.False(underTest.Remove(idle));

            clock.Now += TimeSpan.FromMinutes(1);
            Assert.False(IsIdleEntry(underTest.Next()));
        }

        [Fact]
        public void NextReturnsNullWhenNothingIsUsableAndNothingIsParked()
        {
            var clock = new ManualClock();
            var underTest = ParkingList(clock, true, "a");
            underTest.Remove(Entry("a"));

            Assert.Null(underTest.Next());
        }

        [Fact]
        public void EachParkInARowIsLongerUntilTheParkCountIsReset()
        {
            var clock = new ManualClock();
            var underTest = ParkingList(clock, true, "a");

            Assert.Equal(TimeSpan.FromMinutes(1), underTest.Park(Entry("a")));
            Assert.Equal(TimeSpan.FromMinutes(2), underTest.Park(Entry("a")));
            Assert.Equal(TimeSpan.FromMinutes(4), underTest.Park(Entry("a")));

            underTest.ResetParkCount(Entry("a"));
            Assert.Equal(TimeSpan.FromMinutes(1), underTest.Park(Entry("a")));
        }

        [Fact]
        public void RemovedEntryCannotBeParked()
        {
            var clock = new ManualClock();
            var underTest = ParkingList(clock, true, "a", "b");
            underTest.Remove(Entry("a"));

            Assert.False(underTest.CanPark(Entry("a")));
            Assert.Null(underTest.Park(Entry("a")));
            Assert.Null(Entry("a").UnparkTime);
        }

        [Fact]
        public void HasOtherEligibleIgnoresTheGivenEntryAndParkedEntries()
        {
            var clock = new ManualClock();
            var underTest = ParkingList(clock, true, "a", "b");

            Assert.True(underTest.HasOtherEligible(Entry("a")));

            underTest.Park(Entry("b"));
            Assert.False(underTest.HasOtherEligible(Entry("a")));

            clock.Now += TimeSpan.FromMinutes(1);
            Assert.True(underTest.HasOtherEligible(Entry("a")));
        }

        [Fact]
        public void HasMorePreferredEligibleLooksOnlyAtEntriesBeforeTheGivenOne()
        {
            var clock = new ManualClock();
            var underTest = ParkingList(clock, true, "a", "b", "c");

            Assert.False(underTest.HasMorePreferredEligible(Entry("a")));
            Assert.True(underTest.HasMorePreferredEligible(Entry("b")));

            underTest.Park(Entry("a"));
            Assert.False(underTest.HasMorePreferredEligible(Entry("b")));
            Assert.True(underTest.HasMorePreferredEligible(Entry("c")));

            // Every entry is before one that is not in the list, such as the idle entry.
            underTest.Park(Entry("b"));
            Assert.True(underTest.HasMorePreferredEligible(null));
            underTest.Park(Entry("c"));
            Assert.False(underTest.HasMorePreferredEligible(null));
        }

        [Fact]
        public void TimeUntilEarliestUnparkIsTheShortestRemainingPark()
        {
            var clock = new ManualClock();
            var underTest = ParkingList(clock, true, "a", "b");

            Assert.Null(underTest.TimeUntilEarliestUnpark());

            underTest.Park(Entry("a"));
            clock.Now += TimeSpan.FromSeconds(20);
            underTest.Park(Entry("b"));

            Assert.Equal(TimeSpan.FromSeconds(40), underTest.TimeUntilEarliestUnpark());

            // A park whose delay has passed is not counted, even before anything has observed that.
            clock.Now += TimeSpan.FromSeconds(40);
            Assert.Equal(TimeSpan.FromSeconds(20), underTest.TimeUntilEarliestUnpark());

            clock.Now += TimeSpan.FromSeconds(20);
            Assert.Null(underTest.TimeUntilEarliestUnpark());
        }
    }
}
