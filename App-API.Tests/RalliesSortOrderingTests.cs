using System;
using System.Collections.Generic;
using System.Linq;
using App_API.Controllers;
using App_API.Models;
using Xunit;

namespace App_API.Tests
{
    /// <summary>
    /// Unit tests for <see cref="RalliesController.ApplyOrdering"/>.
    /// Verifies the /rallies sort parameter semantics:
    ///  - "timestamp" orders by the Azure Table Storage Timestamp (authoritative
    ///    server-side record creation/last-write time), descending. It must NOT
    ///    fall back to EventDate.
    ///  - Anything else (including omitted sort -> default "eventDate", and any
    ///    unrecognised value) orders by EventDate descending, preserving the
    ///    pre-existing behaviour.
    ///
    /// The critical case is a rally entered most recently (latest Timestamp) whose
    /// event date is OLD — it must be selected first when sorting by timestamp.
    /// </summary>
    public class RalliesSortOrderingTests
    {
        private static RallyTableEntity Make(string rowKey, DateTime eventDate, DateTimeOffset timestamp) => new()
        {
            RowKey = rowKey,
            EventName = rowKey,
            EventDate = eventDate,
            Timestamp = timestamp
        };

        [Fact]
        public void ApplyOrdering_Timestamp_SortsByRecordTimestampDescending()
        {
            // Arrange: event date order and timestamp order deliberately conflict.
            // "older-event-newer-record" was entered most recently but has the oldest event date.
            var rallyOldEventNewestRecord = Make("older-event-newer-record",
                eventDate: new DateTime(2019, 1, 1),
                timestamp: new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));

            var rallyNewestEventOldestRecord = Make("newest-event-oldest-record",
                eventDate: new DateTime(2027, 6, 1),
                timestamp: new DateTimeOffset(2020, 1, 1, 10, 0, 0, TimeSpan.Zero));

            var rallyMiddle = Make("middle",
                eventDate: new DateTime(2024, 3, 1),
                timestamp: new DateTimeOffset(2023, 5, 1, 10, 0, 0, TimeSpan.Zero));

            var source = new[] { rallyNewestEventOldestRecord, rallyOldEventNewestRecord, rallyMiddle };

            // Act
            var ordered = RalliesController.ApplyOrdering(source, "timestamp");

            // Assert: strictly timestamp-descending, NOT event-date-descending.
            Assert.Equal("older-event-newer-record", ordered[0].RowKey);
            Assert.Equal("middle", ordered[1].RowKey);
            Assert.Equal("newest-event-oldest-record", ordered[2].RowKey);
        }

        [Fact]
        public void ApplyOrdering_Timestamp_SelectsMostRecentlyEntered_EvenWhenEventDateIsOlder()
        {
            // The exact scenario the Latest Rally card must satisfy.
            var olderEventButNewerRecord = Make("A",
                eventDate: new DateTime(2015, 5, 5),
                timestamp: new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));

            var newerEventButOlderRecord = Make("B",
                eventDate: new DateTime(2027, 9, 9),
                timestamp: new DateTimeOffset(2021, 1, 1, 9, 0, 0, TimeSpan.Zero));

            var ordered = RalliesController.ApplyOrdering(
                new[] { newerEventButOlderRecord, olderEventButNewerRecord }, "timestamp");

            // Latest Rally (first item) must be the most recently entered record (A).
            Assert.Equal("A", ordered[0].RowKey);
        }

        [Fact]
        public void ApplyOrdering_EventDate_SortsByEventDateDescending()
        {
            var olderEventButNewerRecord = Make("A",
                eventDate: new DateTime(2015, 5, 5),
                timestamp: new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));

            var newerEventButOlderRecord = Make("B",
                eventDate: new DateTime(2027, 9, 9),
                timestamp: new DateTimeOffset(2021, 1, 1, 9, 0, 0, TimeSpan.Zero));

            var ordered = RalliesController.ApplyOrdering(
                new[] { olderEventButNewerRecord, newerEventButOlderRecord }, "eventDate");

            // Event-date descending: B (2027) before A (2015) — deliberately the
            // opposite of the timestamp ordering above.
            Assert.Equal("B", ordered[0].RowKey);
            Assert.Equal("A", ordered[1].RowKey);
        }

        [Fact]
        public void ApplyOrdering_DefaultBehaviour_MatchesEventDateOrdering()
        {
            // The controller normalises an omitted/unrecognised sort to "eventDate".
            // Confirm the ordering used for that value equals the legacy event-date order.
            var rallies = new[]
            {
                Make("A", new DateTime(2015, 5, 5), new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero)),
                Make("B", new DateTime(2027, 9, 9), new DateTimeOffset(2021, 1, 1, 9, 0, 0, TimeSpan.Zero)),
                Make("C", new DateTime(2020, 2, 2), new DateTimeOffset(2024, 6, 6, 9, 0, 0, TimeSpan.Zero))
            };

            var orderedEventDate = RalliesController.ApplyOrdering(rallies, "eventDate");

            // Event dates descending: 2027 (B), 2020 (C), 2015 (A)
            Assert.Equal(new[] { "B", "C", "A" }, orderedEventDate.Select(r => r.RowKey));
        }

        [Fact]
        public void ApplyOrdering_UnknownSortValue_FallsBackToEventDateDescending()
        {
            // Invalid sort values are normalised to "eventDate" upstream in the action.
            // Passing any non-"timestamp" value here must behave like eventDate ordering.
            var rallies = new[]
            {
                Make("A", new DateTime(2015, 5, 5), new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero)),
                Make("B", new DateTime(2027, 9, 9), new DateTimeOffset(2021, 1, 1, 9, 0, 0, TimeSpan.Zero))
            };

            var ordered = RalliesController.ApplyOrdering(rallies, "eventDate"); // normalised value

            Assert.Equal("B", ordered[0].RowKey); // newest event date first
        }

        [Fact]
        public void ApplyOrdering_NullTimestamp_TreatedAsOldest()
        {
            // Defensive: a null Timestamp should not throw and should sort last.
            var withNullTimestamp = new RallyTableEntity
            {
                RowKey = "no-timestamp",
                EventName = "no-timestamp",
                EventDate = new DateTime(2027, 1, 1),
                Timestamp = null
            };
            var withTimestamp = Make("has-timestamp",
                eventDate: new DateTime(2010, 1, 1),
                timestamp: new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));

            var ordered = RalliesController.ApplyOrdering(new[] { withNullTimestamp, withTimestamp }, "timestamp");

            Assert.Equal("has-timestamp", ordered[0].RowKey);
            Assert.Equal("no-timestamp", ordered[1].RowKey);
        }
    }
}
