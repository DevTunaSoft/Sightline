using Sightline.Core;
using Xunit;

namespace Sightline.Core.Tests;

public sealed class MutationJournalTests
{
    private static SemanticSnapshot Snapshot() =>
        new("snapshot-1", 42, 84, DateTimeOffset.UtcNow,
            Array.Empty<SemanticElement>(), false, null);

    private static SemanticAction Action(string text = "synthetic-private-value") =>
        new(SemanticActionKind.SetValue, "w:42:g1:e1", text);

    [Fact]
    public void Verified_action_clears_pending_record_and_allows_next_action()
    {
        WithJournal(path =>
        {
            using var journal = new FileDesktopMutationJournal(path);
            Assert.True(journal.TryBegin(Snapshot(), Action()));
            Assert.True(journal.HasPending);
            Assert.False(journal.TryBegin(Snapshot(), Action()));
            Assert.True(journal.TryCompleteVerified());
            Assert.False(journal.HasPending);
            Assert.True(journal.TryBegin(Snapshot(), Action("next")));
            Assert.True(journal.TryCompleteVerified());
        });
    }

    [Fact]
    public void Uncertain_action_survives_disposal_and_blocks_restart()
    {
        WithJournal(path =>
        {
            using (var first = new FileDesktopMutationJournal(path))
            {
                Assert.True(first.TryBegin(Snapshot(), Action()));
                first.PreserveUnknown();
            }

            using var restarted = new FileDesktopMutationJournal(path);
            Assert.True(restarted.HasPending);
            Assert.False(restarted.TryBegin(Snapshot(), Action("replayed")));
            // An external, trusted application check is required to reconcile.
            Assert.True(restarted.TryCompleteVerified());
            Assert.False(restarted.HasPending);
        });
    }

    [Fact]
    public void Stored_record_never_contains_typed_value_or_private_page_text()
    {
        WithJournal(path =>
        {
            const string secret = "private-canary-384837";
            using var journal = new FileDesktopMutationJournal(path);
            Assert.True(journal.TryBegin(
                Snapshot() with { SnapshotId = "snapshot\nprivate-canary-384837" },
                Action(secret)));
            journal.PreserveUnknown(); // Release file lock before inspection.
            var stored = File.ReadAllText(path);
            Assert.Contains("sightline-mutation-v1", stored);
            Assert.DoesNotContain(secret, stored);
            Assert.Contains("process=42", stored);
            Assert.Contains("kind=SetValue", stored);
        });
    }

    [Fact]
    public void Two_independent_journals_cannot_begin_the_same_mutation()
    {
        WithJournal(path =>
        {
            using var first = new FileDesktopMutationJournal(path);
            using var second = new FileDesktopMutationJournal(path);
            Assert.True(first.TryBegin(Snapshot(), Action()));
            Assert.False(second.TryBegin(Snapshot(), Action()));
            first.PreserveUnknown();
            Assert.False(second.TryBegin(Snapshot(), Action()));
        });
    }

    [Fact]
    public async Task Concurrent_journal_instances_allow_only_one_atomic_begin()
    {
        var directory = Path.Combine(Path.GetTempPath(),
            "sightline-journal-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "pending.txt");
            using var first = new FileDesktopMutationJournal(path);
            using var second = new FileDesktopMutationJournal(path);
            var results = await Task.WhenAll(
                Task.Run(() => first.TryBegin(Snapshot(), Action())),
                Task.Run(() => second.TryBegin(Snapshot(), Action())));
            Assert.Single(results, result => result);
            Assert.True(File.Exists(path));
            first.PreserveUnknown();
            second.PreserveUnknown();
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Missing_journal_directory_fails_closed_without_creating_a_process()
    {
        WithJournal(path =>
        {
            using var journal = new FileDesktopMutationJournal(
                Path.Combine(Path.GetDirectoryName(path)!, "missing-directory", "pending"));
            Assert.False(journal.TryBegin(Snapshot(), Action()));
            Assert.False(journal.HasPending);
        });
    }

    [Fact]
    public void One_pending_record_has_bounded_disk_footprint_with_no_action_values()
    {
        WithJournal(path =>
        {
            using var journal = new FileDesktopMutationJournal(path);
            var longValue = new string('Q', DesktopActionValidation.MaxValueChars);
            Assert.True(journal.TryBegin(Snapshot(), Action(longValue)));
            Assert.InRange(new FileInfo(path).Length, 1, 512);
            journal.PreserveUnknown();
            Assert.DoesNotContain(longValue, File.ReadAllText(path));
        });
    }

    [Fact]
    public void Relative_paths_are_rejected_before_any_write()
    {
        Assert.Throws<ArgumentException>(() => new FileDesktopMutationJournal("relative.pending"));
    }

    [Fact]
    public void Pending_reader_returns_none_when_no_record_exists()
    {
        WithJournal(path =>
        {
            using var journal = new FileDesktopMutationJournal(path);
            var read = journal.TryReadPending();
            Assert.Equal(PendingMutationReadStatus.None, read.Status);
            Assert.Null(read.Summary);
        });
    }

    [Fact]
    public void Pending_reader_round_trips_begun_record_without_secret_text()
    {
        WithJournal(path =>
        {
            const string secret = "private-canary-918273";
            using var journal = new FileDesktopMutationJournal(path);
            var before = DateTimeOffset.UtcNow;
            Assert.True(journal.TryBegin(Snapshot(), Action(secret)));
            journal.PreserveUnknown(); // Release the writer lock, as the executor does for unknown effects.
            var read = journal.TryReadPending();
            Assert.Equal(PendingMutationReadStatus.Readable, read.Status);
            var summary = Assert.IsType<PendingMutationSummary>(read.Summary);
            Assert.Equal("sightline-mutation-v1", summary.Version);
            Assert.Equal(42, summary.ProcessId);
            Assert.Equal(84, summary.WindowHandle);
            Assert.Equal(SemanticActionKind.SetValue, summary.Kind);
            Assert.NotEqual(Guid.Empty, summary.RecordId);
            Assert.InRange(summary.Timestamp, before.AddSeconds(-5), DateTimeOffset.UtcNow.AddSeconds(5));
            Assert.DoesNotContain(secret, summary.ToString());
            Assert.True(journal.HasPending, "Reading must never clear the record.");
        });
    }

    [Fact]
    public void Corrupt_pending_record_reads_unreadable_and_stays_pending()
    {
        WithJournal(path =>
        {
            File.WriteAllText(path, "not-a-sightline-record\nprocess=42\n");
            using var journal = new FileDesktopMutationJournal(path);
            var read = journal.TryReadPending();
            Assert.Equal(PendingMutationReadStatus.Unreadable, read.Status);
            Assert.Null(read.Summary);
            Assert.True(journal.HasPending);
            Assert.False(journal.TryBegin(Snapshot(), Action()), "An unreadable record still blocks new mutations.");
        });
    }

    [Fact]
    public void Pending_record_with_missing_field_reads_unreadable_and_stays_pending()
    {
        WithJournal(path =>
        {
            // Valid header and most fields, but no timestamp line.
            File.WriteAllText(path, string.Join('\n',
                "sightline-mutation-v1",
                "process=42",
                "window=84",
                "record-id=" + Guid.NewGuid().ToString("N"),
                "kind=Invoke",
                ""));
            using var journal = new FileDesktopMutationJournal(path);
            Assert.Equal(PendingMutationReadStatus.Unreadable, journal.TryReadPending().Status);
            Assert.True(journal.HasPending);
        });
    }

    [Fact]
    public void Oversized_pending_record_reads_unreadable_and_stays_pending()
    {
        WithJournal(path =>
        {
            var oversized = "sightline-mutation-v1\n" + new string('x', FileDesktopMutationJournal.MaxPendingRecordBytes) + "\n";
            File.WriteAllText(path, oversized);
            Assert.True(new FileInfo(path).Length > FileDesktopMutationJournal.MaxPendingRecordBytes);
            using var journal = new FileDesktopMutationJournal(path);
            Assert.Equal(PendingMutationReadStatus.Unreadable, journal.TryReadPending().Status);
            Assert.True(journal.HasPending);
            Assert.False(journal.TryBegin(Snapshot(), Action()));
        });
    }

    [Fact]
    public void Completion_outcomes_clear_the_pending_record()
    {
        foreach (var outcome in new[]
        {
            MutationJournalCompletionOutcome.VerifiedEffect,
            MutationJournalCompletionOutcome.VerifiedNoEffect,
            MutationJournalCompletionOutcome.DiscardedUnreadable
        })
        {
            WithJournal(path =>
            {
                using var journal = new FileDesktopMutationJournal(path);
                Assert.True(journal.TryBegin(Snapshot(), Action()));
                Assert.True(journal.TryCompleteWithOutcome(outcome));
                Assert.False(journal.HasPending);
                Assert.Equal(PendingMutationReadStatus.None, journal.TryReadPending().Status);
            });
        }
    }

    [Fact]
    public void Undefined_completion_outcome_fails_closed_and_clears_nothing()
    {
        WithJournal(path =>
        {
            using var journal = new FileDesktopMutationJournal(path);
            Assert.True(journal.TryBegin(Snapshot(), Action()));
            Assert.False(journal.TryCompleteWithOutcome((MutationJournalCompletionOutcome)999));
            Assert.True(journal.HasPending);
        });
    }

    [Fact]
    public void Verified_no_effect_completion_does_not_change_verified_path_semantics()
    {
        WithJournal(path =>
        {
            using var journal = new FileDesktopMutationJournal(path);
            Assert.True(journal.TryBegin(Snapshot(), Action()));
            // The executor's verified clear is TryCompleteVerified; a host
            // "did not happen" attestation is a distinct outcome that leaves
            // that verified path (including its false-when-nothing-pending
            // behavior) exactly as it was.
            Assert.True(journal.TryCompleteWithOutcome(MutationJournalCompletionOutcome.VerifiedNoEffect));
            Assert.False(journal.HasPending);
            Assert.False(journal.TryCompleteVerified(), "Nothing pending: verified completion must not invent a clear.");
            Assert.True(journal.TryBegin(Snapshot(), Action("next")));
            Assert.True(journal.TryCompleteVerified(), "Verified path still clears a begun record.");
            Assert.False(journal.HasPending);
        });
    }

    [Fact]
    public async Task Concurrent_pending_readers_are_safe_and_consistent()
    {
        await WithJournalAsync(async path =>
        {
            using var journal = new FileDesktopMutationJournal(path);
            Assert.True(journal.TryBegin(Snapshot(), Action()));
            journal.PreserveUnknown(); // Release the writer lock before concurrent reads.
            var reads = await Task.WhenAll(
                Enumerable.Range(0, 32).Select(_ => Task.Run(() => journal.TryReadPending())));
            Assert.All(reads, read =>
            {
                Assert.Equal(PendingMutationReadStatus.Readable, read.Status);
                Assert.Equal(42, read.Summary!.ProcessId);
                Assert.Equal(84, read.Summary.WindowHandle);
            });
            Assert.True(journal.HasPending, "Concurrent reads must never clear the record.");
        });
    }

    [Fact]
    public async Task Pending_readers_racing_completion_never_throw()
    {
        await WithJournalAsync(async path =>
        {
            using var journal = new FileDesktopMutationJournal(path);
            Assert.True(journal.TryBegin(Snapshot(), Action()));
            journal.PreserveUnknown();
            var readers = Enumerable.Range(0, 16)
                .Select(_ => Task.Run(() => journal.TryReadPending()))
                .ToArray();
            var completed = Task.Run(() =>
                journal.TryCompleteWithOutcome(MutationJournalCompletionOutcome.VerifiedNoEffect));
            var reads = await Task.WhenAll(readers);
            Assert.True(await completed);
            Assert.All(reads, read =>
                Assert.Contains(read.Status,
                    new[] { PendingMutationReadStatus.None, PendingMutationReadStatus.Readable }));
            Assert.False(journal.HasPending);
        });
    }

    [Fact]
    public void Default_journal_path_is_fixed_under_sightline_local_app_data()
    {
        var localAppData = Path.Combine(Path.GetTempPath(), "fake-local-app-data");
        var resolved = DesktopMutationJournalPaths.ResolveDefaultPendingFilePath(localAppData);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(localAppData, "Sightline", "journal", "pending-mutation.txt")),
            resolved);
        Assert.True(DesktopMutationJournalPaths.IsPathUnderSightlineRoot(resolved, localAppData));
        Assert.True(DesktopMutationJournalPaths.IsPathUnderSightlineRoot(
            Path.Combine(localAppData, "Sightline", "other.txt"), localAppData));
    }

    [Fact]
    public void Journal_path_validation_rejects_outside_sibling_and_relative_paths()
    {
        var localAppData = Path.Combine(Path.GetTempPath(), "fake-local-app-data");
        Assert.False(DesktopMutationJournalPaths.IsPathUnderSightlineRoot(
            Path.Combine(Path.GetTempPath(), "evil", "pending-mutation.txt"), localAppData));
        // Sibling-prefix trick: "SightlineEvil" must not pass as "Sightline".
        Assert.False(DesktopMutationJournalPaths.IsPathUnderSightlineRoot(
            Path.Combine(localAppData, "SightlineEvil", "pending-mutation.txt"), localAppData));
        Assert.False(DesktopMutationJournalPaths.IsPathUnderSightlineRoot(
            Path.Combine(localAppData, "Sightline"), localAppData));
        Assert.False(DesktopMutationJournalPaths.IsPathUnderSightlineRoot(
            "relative\\pending-mutation.txt", localAppData));
        Assert.False(DesktopMutationJournalPaths.IsPathUnderSightlineRoot(null, localAppData));
        Assert.False(DesktopMutationJournalPaths.IsPathUnderSightlineRoot(
            Path.Combine(localAppData, "Sightline", "journal", "pending-mutation.txt"), "relative-root"));
    }

    [Fact]
    public void Journal_override_directory_must_be_absolute_but_is_otherwise_honored()
    {
        var localAppData = Path.Combine(Path.GetTempPath(), "fake-local-app-data");
        var overrideDirectory = Path.Combine(Path.GetTempPath(), "sightline-test-journal");
        Assert.Equal(
            Path.GetFullPath(Path.Combine(overrideDirectory, "pending-mutation.txt")),
            DesktopMutationJournalPaths.ResolvePendingFilePath(overrideDirectory, localAppData));
        Assert.Equal(
            DesktopMutationJournalPaths.ResolveDefaultPendingFilePath(localAppData),
            DesktopMutationJournalPaths.ResolvePendingFilePath(null, localAppData));
        Assert.Throws<ArgumentException>(() =>
            DesktopMutationJournalPaths.ResolvePendingFilePath("relative-journal-dir", localAppData));
    }

    [Fact]
    public void Preexisting_entry_probe_distinguishes_missing_empty_and_populated_directories()
    {
        var directory = Path.Combine(Path.GetTempPath(),
            "sightline-journal-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.False(DesktopMutationJournalPaths.DirectoryHasAnyPreexistingEntry(directory),
                "A nonexistent directory has no pre-existing entries.");

            Directory.CreateDirectory(directory);
            Assert.False(DesktopMutationJournalPaths.DirectoryHasAnyPreexistingEntry(directory),
                "An existing but empty directory has no pre-existing entries.");

            var file = Path.Combine(directory, "sentinel.txt");
            File.WriteAllText(file, "x");
            Assert.True(DesktopMutationJournalPaths.DirectoryHasAnyPreexistingEntry(directory),
                "A directory containing a file is pre-existing and non-empty.");

            File.Delete(file);
            Directory.CreateDirectory(Path.Combine(directory, "subdir"));
            Assert.True(DesktopMutationJournalPaths.DirectoryHasAnyPreexistingEntry(directory),
                "A directory containing only a subdirectory is still non-empty.");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static void WithJournal(Action<string> test)
    {
        var directory = Path.Combine(Path.GetTempPath(),
            "sightline-journal-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try { test(Path.Combine(directory, "pending.txt")); }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task WithJournalAsync(Func<string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(),
            "sightline-journal-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try { await test(Path.Combine(directory, "pending.txt")); }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
