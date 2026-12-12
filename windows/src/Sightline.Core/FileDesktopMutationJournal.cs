using System.Globalization;
using System.Text;

namespace Sightline.Core;

/// <summary>How a trusted host attested the resolution of a pending mutation record.</summary>
public enum MutationJournalCompletionOutcome
{
    /// <summary>Independent evidence proved the intended effect happened.</summary>
    VerifiedEffect,

    /// <summary>The operator verified in the target application that the effect did not happen.</summary>
    VerifiedNoEffect,

    /// <summary>The pending record was unreadable and the operator explicitly discarded it after warning.</summary>
    DiscardedUnreadable
}

public enum PendingMutationReadStatus
{
    /// <summary>No pending record file exists.</summary>
    None,

    /// <summary>The pending record parsed and validated.</summary>
    Readable,

    /// <summary>A pending record exists but is corrupt, oversized, incomplete, or unreadable.</summary>
    Unreadable
}

/// <summary>
/// Bounded summary of a pending v1 mutation record. The on-disk record contains
/// only version, process, window, a random record ID, action kind, and timestamp;
/// this summary deliberately has no target, value, or secret fields because the
/// record never stores them.
/// </summary>
public sealed record PendingMutationSummary(
    string Version,
    int ProcessId,
    long WindowHandle,
    Guid RecordId,
    SemanticActionKind Kind,
    DateTimeOffset Timestamp);

/// <summary>Result of a bounded pending-record read. Unreadable never throws and never clears the record.</summary>
public sealed record PendingMutationRead(
    PendingMutationReadStatus Status,
    PendingMutationSummary? Summary = null);

/// <summary>
/// Write-ahead safeguard for one desktop mutation at a time. A pending record
/// blocks all later mutations, including after process restart. No input values
/// or observed field text are written. A trusted caller must independently
/// verify an effect before clearing its record.
/// </summary>
public interface IDesktopMutationJournal
{
    bool HasPending { get; }
    bool TryBegin(SemanticSnapshot snapshot, SemanticAction action);
    bool TryCompleteVerified();
    bool TryCompleteWithOutcome(MutationJournalCompletionOutcome outcome);
    PendingMutationRead TryReadPending();
    void PreserveUnknown();
}

/// <summary>
/// Fixed per-user journal location and its validation. Pure path logic only:
/// directory creation and ACL hardening stay in the trusted App host so Core
/// remains UI/OS-light. The default location is not user-editable; an override
/// directory is a host test seam and must still be fully qualified.
/// </summary>
public static class DesktopMutationJournalPaths
{
    public const string SightlineDirectoryName = "Sightline";
    public const string JournalDirectoryName = "journal";
    public const string PendingFileName = "pending-mutation.txt";

    public static string GetSightlineRootDirectory(string localApplicationDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localApplicationDataDirectory);
        if (!Path.IsPathFullyQualified(localApplicationDataDirectory))
            throw new ArgumentException("LocalAppData directory must be fully qualified.", nameof(localApplicationDataDirectory));
        return Path.GetFullPath(Path.Combine(localApplicationDataDirectory, SightlineDirectoryName));
    }

    public static string ResolveDefaultPendingFilePath(string localApplicationDataDirectory) =>
        Path.GetFullPath(Path.Combine(
            GetSightlineRootDirectory(localApplicationDataDirectory),
            JournalDirectoryName,
            PendingFileName));

    public static string ResolveDefaultPendingFilePath() =>
        ResolveDefaultPendingFilePath(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>
    /// Lexical (non-reparse-resolving) check that a supplied absolute path lies
    /// strictly under <c>%LocalAppData%\Sightline</c>. Reparse-point checks on
    /// the actual directories remain the host's provisioning duty.
    /// </summary>
    public static bool IsPathUnderSightlineRoot(string? candidatePath, string localApplicationDataDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(candidatePath) ||
                !Path.IsPathFullyQualified(candidatePath) ||
                string.IsNullOrWhiteSpace(localApplicationDataDirectory) ||
                !Path.IsPathFullyQualified(localApplicationDataDirectory))
                return false;

            var root = Path.GetFullPath(Path.Combine(localApplicationDataDirectory, SightlineDirectoryName));
            var rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var fullCandidate = Path.GetFullPath(candidatePath);
            return fullCandidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsPathUnderSightlineRoot(string? candidatePath) =>
        IsPathUnderSightlineRoot(
            candidatePath,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>
    /// Bounded pre-existence probe for host provisioning: true when the
    /// directory exists and contains at least one file or subdirectory.
    /// Enumerates at most one entry; a directory that does not exist is not
    /// "pre-existing". Callers fail closed on enumeration errors.
    /// </summary>
    public static bool DirectoryHasAnyPreexistingEntry(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        if (!Directory.Exists(directoryPath))
            return false;
        using var entries = Directory.EnumerateFileSystemEntries(directoryPath).GetEnumerator();
        return entries.MoveNext();
    }

    /// <summary>
    /// Resolves the pending file for an optional host override directory. A
    /// supplied override must be fully qualified; it skips fixed-root validation
    /// (test seam only) but is never reinterpreted as a relative path.
    /// </summary>
    public static string ResolvePendingFilePath(string? overrideDirectory, string localApplicationDataDirectory)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
        {
            if (!Path.IsPathFullyQualified(overrideDirectory))
                throw new ArgumentException("Journal directory override must be fully qualified.", nameof(overrideDirectory));
            return Path.GetFullPath(Path.Combine(overrideDirectory, PendingFileName));
        }

        return ResolveDefaultPendingFilePath(localApplicationDataDirectory);
    }
}

/// <summary>
/// Small, synchronous, write-through, create-new journal. It never queues actions,
/// runs background work, or holds an unbounded history in RAM.
/// </summary>
public sealed class FileDesktopMutationJournal : IDesktopMutationJournal, IDisposable
{
    /// <summary>Hard ceiling for a pending record; anything larger is unreadable, never partially parsed.</summary>
    public const int MaxPendingRecordBytes = 512;

    private const string RecordVersion = "sightline-mutation-v1";

    private readonly string _path;
    private readonly object _gate = new();
    private FileStream? _pendingStream;

    public FileDesktopMutationJournal(string pendingFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pendingFilePath);
        if (!Path.IsPathFullyQualified(pendingFilePath))
            throw new ArgumentException("Journal path must be fully qualified.", nameof(pendingFilePath));
        _path = Path.GetFullPath(pendingFilePath);
    }

    public bool HasPending => File.Exists(_path);

    public bool TryBegin(SemanticSnapshot snapshot, SemanticAction action)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(action);
        if (!DesktopActionValidation.IsValid(action)) return false;
        lock (_gate)
        {
            if (_pendingStream is not null || File.Exists(_path)) return false;
            FileStream? opened = null;
            try
            {
                // CreateNew is atomic across processes. An old unresolved record
                // is never silently overwritten, even after a crash.
                opened = new FileStream(_path, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, bufferSize: 256, options: FileOptions.WriteThrough);
                var record = string.Join('\n',
                    RecordVersion,
                    "process=" + snapshot.ProcessId.ToString(CultureInfo.InvariantCulture),
                    "window=" + snapshot.WindowHandle.ToString(CultureInfo.InvariantCulture),
                    // Use a fresh record ID: even observed element labels,
                    // snapshot identifiers and refs may contain private text.
                    "record-id=" + Guid.NewGuid().ToString("N"),
                    "kind=" + action.Kind,
                    "timestamp=" + DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    "");
                var bytes = Encoding.UTF8.GetBytes(record);
                opened.Write(bytes);
                opened.Flush(flushToDisk: true);
                _pendingStream = opened;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Preserve even a partially written file: unknown means no retry.
                opened?.Dispose();
                return false;
            }
        }
    }

    /// <summary>
    /// Bounded, header-validated read of the pending v1 record into a summary.
    /// Never throws and never clears or repairs the file: a missing file reads
    /// as <see cref="PendingMutationReadStatus.None"/>; anything present but
    /// corrupt, oversized (over 512 bytes), incomplete, or inaccessible reads
    /// as <see cref="PendingMutationReadStatus.Unreadable"/> and stays pending.
    /// </summary>
    public PendingMutationRead TryReadPending()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path))
                    return new PendingMutationRead(PendingMutationReadStatus.None);

                byte[] buffer = new byte[MaxPendingRecordBytes + 1];
                int read = 0;
                using (var stream = new FileStream(
                    _path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                    bufferSize: MaxPendingRecordBytes, options: FileOptions.SequentialScan))
                {
                    if (stream.Length > MaxPendingRecordBytes)
                        return new PendingMutationRead(PendingMutationReadStatus.Unreadable);
                    int chunk;
                    while (read < buffer.Length &&
                           (chunk = stream.Read(buffer, read, buffer.Length - read)) > 0)
                        read += chunk;
                }

                if (read > MaxPendingRecordBytes)
                    return new PendingMutationRead(PendingMutationReadStatus.Unreadable);

                string text;
                try
                {
                    text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                        .GetString(buffer, 0, read);
                }
                catch (DecoderFallbackException)
                {
                    return new PendingMutationRead(PendingMutationReadStatus.Unreadable);
                }

                var summary = TryParsePendingRecord(text);
                return summary is null
                    ? new PendingMutationRead(PendingMutationReadStatus.Unreadable)
                    : new PendingMutationRead(PendingMutationReadStatus.Readable, summary);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // Cleared concurrently between the existence check and the open.
                return new PendingMutationRead(PendingMutationReadStatus.None);
            }
            catch
            {
                // Sharing violations, access failures, and any other read fault
                // are inconclusive: report unreadable, never throw, never clear.
                return new PendingMutationRead(PendingMutationReadStatus.Unreadable);
            }
        }
    }

    private static PendingMutationSummary? TryParsePendingRecord(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
            lines[i] = lines[i].TrimEnd('\r');

        // TryBegin ends the record with a final newline, yielding one trailing
        // empty entry. Exactly one such entry is tolerated; anything else must
        // be exactly the six v1 lines.
        var count = lines.Length;
        if (count > 0 && lines[count - 1].Length == 0)
            count--;
        if (count != 6 || lines[0] != RecordVersion)
            return null;

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < count; i++)
        {
            var separator = lines[i].IndexOf('=');
            if (separator <= 0)
                return null;
            var key = lines[i][..separator];
            var value = lines[i][(separator + 1)..];
            if (value.Length == 0 || !fields.TryAdd(key, value))
                return null;
        }

        if (fields.Count != 5 ||
            !fields.TryGetValue("process", out var processText) ||
            !int.TryParse(processText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var processId) ||
            processId <= 0 ||
            !fields.TryGetValue("window", out var windowText) ||
            !long.TryParse(windowText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var windowHandle) ||
            windowHandle <= 0 ||
            !fields.TryGetValue("record-id", out var recordIdText) ||
            !Guid.TryParseExact(recordIdText, "N", out var recordId) ||
            !fields.TryGetValue("kind", out var kindText) ||
            !Enum.TryParse(kindText, ignoreCase: false, out SemanticActionKind kind) ||
            !Enum.IsDefined(kind) ||
            !string.Equals(kind.ToString(), kindText, StringComparison.Ordinal) ||
            !fields.TryGetValue("timestamp", out var timestampText) ||
            !DateTimeOffset.TryParseExact(timestampText, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
            return null;

        return new PendingMutationSummary(RecordVersion, processId, windowHandle, recordId, kind, timestamp);
    }

    /// <summary>
    /// Clear only after verified UIA readback or separate trusted application
    /// evidence. Returns false on any failure; never assumes deletion succeeded.
    /// Delegates to <see cref="TryCompleteWithOutcome"/> with
    /// <see cref="MutationJournalCompletionOutcome.VerifiedEffect"/>, preserving
    /// the executor's verified path exactly.
    /// </summary>
    public bool TryCompleteVerified() =>
        TryCompleteWithOutcome(MutationJournalCompletionOutcome.VerifiedEffect);

    /// <summary>
    /// Clears the pending record under an explicit host attestation: the effect
    /// was verified, the operator verified it did not happen, or an unreadable
    /// record was knowingly discarded. Only trusted host attestation paths may
    /// call this with anything other than <see cref="MutationJournalCompletionOutcome.VerifiedEffect"/>;
    /// the executor itself preserves unknown effects and never attests on the
    /// operator's behalf. Undefined outcomes fail closed and clear nothing.
    /// </summary>
    public bool TryCompleteWithOutcome(MutationJournalCompletionOutcome outcome)
    {
        if (!Enum.IsDefined(outcome)) return false;
        lock (_gate)
        {
            _pendingStream?.Dispose();
            _pendingStream = null;
            try
            {
                if (!File.Exists(_path)) return false;
                File.Delete(_path);
                return !File.Exists(_path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    public void PreserveUnknown()
    {
        lock (_gate)
        {
            _pendingStream?.Dispose();
            _pendingStream = null;
            // The file intentionally survives disposal and process restarts.
        }
    }

    public void Dispose() => PreserveUnknown();
}
