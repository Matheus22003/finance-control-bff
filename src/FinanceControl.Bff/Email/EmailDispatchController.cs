using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace FinanceControl.Bff.Email;

public sealed class EmailDispatchOptions
{
    public string ControlPath { get; set; } = "/run/finance-control-email/control.json";
    public string JournalPath { get; set; } = "/var/lib/finance-control-email";
}

public sealed record EmailDispatchStatus(
    string State, string RequestedState, string? Generation, int InFlight,
    int Unresolved, string InstanceId, string? Fault);

// One instance and one durable journal per BFF replica. No payloads or credentials
// belong here. A crash/unknown delivery requires operator reconciliation, not retry.
public sealed partial class EmailDispatchController : IDisposable
{
    private readonly object _sync = new();
    private readonly EmailDispatchOptions _options;
    private readonly string _instanceId = Guid.NewGuid().ToString("D");
    private readonly Dictionary<Guid, JournalEntry> _entries = new();
    private readonly HashSet<Guid> _active = new();
    private FileStream? _journal;
    private string? _fault;
    private bool _disposed;

    public EmailDispatchController(IOptions<EmailDispatchOptions> options) : this(options, false) { }

    internal EmailDispatchController(IOptions<EmailDispatchOptions> options, bool reconcileOnly)
    {
        _options = options.Value;
        try
        {
            if (!Path.IsPathFullyQualified(_options.ControlPath) ||
                !Path.IsPathFullyQualified(_options.JournalPath) ||
                !Directory.Exists(_options.JournalPath))
            {
                _fault = "journal_configuration_invalid";
                return;
            }

            var path = Path.Combine(_options.JournalPath, "dispatch-journal.json");
            // CreateNew distinguishes an empty interrupted/corrupt journal from a new one.
            var created = false;
            try
            {
                _journal = new FileStream(path, reconcileOnly ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 4096, FileOptions.WriteThrough);
                created = !reconcileOnly;
            }
            catch (IOException) when (File.Exists(path))
            {
                _journal = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.None, 4096, FileOptions.WriteThrough);
            }

            if (created)
            {
                Persist();
                SyncDirectory(_options.JournalPath);
            }
            else
            {
                if (_journal.Length is <= 0 or > 1_048_576)
                    throw new InvalidDataException();
                var data = JsonSerializer.Deserialize<JournalData>(_journal);
                if (data is null || data.Version != 1 || data.Entries is null)
                    throw new InvalidDataException();
                foreach (var entry in data.Entries)
                {
                    if (entry.Id == Guid.Empty || entry.Kind is not ("outbox" or "delivery") ||
                        !Guid.TryParseExact(entry.Generation, "D", out _) ||
                        !_entries.TryAdd(entry.Id, entry))
                        throw new InvalidDataException();
                }
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
                                           JsonException or ArgumentException)
        {
            _fault = "journal_unavailable_or_invalid";
        }
    }

    public EmailDispatchStatus GetStatus()
    {
        lock (_sync)
        {
            var signal = ReadSignal();
            var unresolved = _entries.Count - _active.Count;
            var state = _active.Count > 0 || unresolved > 0 || _fault is not null
                ? "Pausing"
                : signal.State == "Running" ? "Running" : "Paused";
            // In-flight work does not make a healthy Running signal Pausing.
            if (signal.State == "Running" && unresolved == 0 && _fault is null)
                state = "Running";
            return new(state, signal.State, signal.Generation, _active.Count,
                unresolved, _instanceId, _fault);
        }
    }

    public Operation? TryBegin(string kind) => Begin(kind, null, null);

    internal Operation? TryBeginQa(Guid operation, string transport) =>
        operation != Guid.Empty && transport is "smtp" or "brevo" ? Begin("delivery", operation, transport) : null;

    private Operation? Begin(string kind, Guid? qaOperation, string? transport)
    {
        if (kind is not ("outbox" or "delivery")) throw new ArgumentOutOfRangeException(nameof(kind));
        lock (_sync)
        {
            var signal = ReadSignal();
            if (signal.State != "Running" || _fault is not null ||
                _entries.Count != _active.Count || _entries.Count >= 1024)
                return null;

            var id = Guid.NewGuid();
            _entries.Add(id, new(id, kind, signal.Generation!, qaOperation, transport));
            // Flush admission BEFORE any claim or provider request.
            try { Persist(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _fault = "journal_write_failed";
                return null;
            }
            _active.Add(id);
            return new Operation(this, id);
        }
    }

    private (string State, string? Generation) ReadSignal()
    {
        if (_disposed) return ("Invalid", null);
        try
        {
            using var stream = File.OpenRead(_options.ControlPath);
            if (stream.Length is <= 0 or > 4096) return ("Invalid", null);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return ("Invalid", null);
            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != 2 || properties.Count(p => p.Name == "state") != 1 ||
                properties.Count(p => p.Name == "generation") != 1 ||
                !root.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("generation", out var generation) || generation.ValueKind != JsonValueKind.String ||
                state.GetString() is not ("Running" or "Paused") ||
                !Guid.TryParseExact(generation.GetString(), "D", out var id) || id == Guid.Empty)
                return ("Invalid", null);
            return (state.GetString()!, generation.GetString());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           JsonException or ArgumentException)
        {
            return ("Invalid", null);
        }
    }

    private void Persist()
    {
        if (_journal is null) throw new IOException("Journal unavailable.");
        // Rewrite the already durable inode. A torn write is invalid on restart
        // and fails closed. No unlink/rename window can lose an admission.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new JournalData(1, _entries.Values.ToArray()));
        _journal.Position = 0;
        _journal.Write(bytes);
        _journal.SetLength(bytes.Length);
        _journal.Flush(flushToDisk: true);
    }

    private void Finish(Guid id, bool completed)
    {
        lock (_sync)
        {
            _active.Remove(id);
            if (!completed) return; // Keep the durable entry unresolved.
            var entry = _entries[id];
            _entries.Remove(id);
            try { Persist(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _entries[id] = entry;
                _fault = "journal_write_failed";
                throw new IOException("Email operation requires reconciliation.", exception);
            }
        }
    }

    private void SetReference(Guid id, Guid reference)
    {
        lock (_sync)
        {
            _entries[id] = _entries[id] with { Reference = reference };
            try { Persist(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _fault = "journal_write_failed";
                throw new IOException("Email operation requires reconciliation.", exception);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _fault ??= "controller_stopped";
            _journal?.Dispose();
        }
    }

    private static void SyncDirectory(string path)
    {
        // Production containers are Linux. Windows tests can still exercise the
        // controller, but do not establish Linux power-loss durability.
        if (!OperatingSystem.IsLinux()) return;
        var fd = OpenDirectory(path, 0x10000); // Linux O_DIRECTORY | O_RDONLY
        if (fd < 0) throw new IOException("Journal directory unavailable.");
        try
        {
            if (Fsync(fd) != 0) throw new IOException("Journal directory sync failed.");
        }
        finally { Close(fd); }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenDirectory(string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int fd);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fd);

    private sealed record JournalData(int Version, JournalEntry[] Entries);
    private sealed record JournalEntry(Guid Id, string Kind, string Generation, Guid? Reference,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? QaTransport = null);

    public sealed class Operation : IDisposable
    {
        private readonly EmailDispatchController _owner;
        private readonly Guid _id;
        private bool _completed;
        private bool _disposed;

        internal Operation(EmailDispatchController owner, Guid id) { _owner = owner; _id = id; }
        internal string QaCorrelation => $"fcqa2-{_id:N}";
        internal bool RecordRejection(string authorizationDirectory, QaSubmissionRejectedException rejection) =>
            _owner.RecordQaRejection(_id, authorizationDirectory, rejection);
        public void SetOutboxReference(Guid id) => _owner.SetReference(_id, id);
        public void Complete() => _completed = true;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner.Finish(_id, _completed);
        }
    }
}
