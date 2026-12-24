using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Duckpanel;

public sealed class DuckpanelOptions
{
    /// <summary>Receives the URL, method and default endpoint name. Return a safe name,
    /// or null or an empty string to omit the call. Exceptions keep the default name.</summary>
    public Func<string, string, string, string?>? NetworkName { get; set; }

    public string? Endpoint { get; set; }
    public string? StorageDirectory { get; set; }
    public Action<string> Logger { get; set; } = Console.Error.WriteLine;
    public int FlushAt { get; set; } = 50;
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(10);
    public int MaxQueuedEvents { get; set; } = 10000;
    public object? Ttl { get; set; }
    public bool OptOutByDefault { get; set; }
    public string? AppVersion { get; set; }
    public bool CaptureConsole { get; set; }
    /// <summary>Which kinds of performance measuring are on.</summary>
    public PerformanceOptions Performance { get; set; } = new();
    /// <summary>Share of installs, 0 to 1, that measure screen loads, frames and network calls.
    /// Drawn once per install and kept. Out-of-range values are clamped with a warning.</summary>
    public double PerformanceSampleRate { get; set; } = 1;

    /// <summary>Minimum hang duration in milliseconds. Defaults to 500 and cannot be below 250.</summary>
    public double HangThresholdMs { get; set; } = 500;
    /// <summary>Milliseconds before a main-thread hang becomes an error. Nonpositive disables hang errors.</summary>
    public double HangErrorMs { get; set; } = 2000;
    internal int? ProcessId { get; set; }
    internal Func<string, long?>? Inode { get; set; }
    internal string AppRoot { get; set; } = "/data/app/";
    internal Func<int, long, ExitRecord?>? ExitRecord { get; set; }
    internal Action<DuckpanelClient, bool>? NativeConsent { get; set; }
    internal Action? NativeClose { get; set; }
    internal Action<byte[]>? CrashContext { get; set; }
    internal Func<string?>? NativeSampler { get; set; }
    /// <summary>Request screenshots on eligible errors where supported. Off by default.</summary>
    public bool AttachScreenshot { get; set; }
    /// <summary>Include recent device logs on eligible errors. Off by default.</summary>
    public bool AttachLogs { get; set; }
    /// <summary>Which errors can carry attachments. Defaults to unhandled errors.</summary>
    public AttachOn AttachOn { get; set; }
    /// <summary>Screen names to exclude from screenshots. Only * is a wildcard.</summary>
    public IList<string>? NoScreenshotOn { get; set; }
    /// <summary>Mask sensitive regions before encoding screenshots. Defaults to true.</summary>
    public bool Mask { get; set; } = true;
    /// <summary>Return false to veto an attachment before capture.</summary>
    public Func<AttachmentInfo, bool>? BeforeAttachment { get; set; }
    internal Action<ScreenshotRequest>? ScreenshotSource { get; set; }
    internal Func<bool>? NoCaptureShown { get; set; }

    public bool CaptureErrors { get; set; } = true;
    /// <summary>Edit an error report or return null to discard it. Values may be string,
    /// long, double, bool, null, IDictionary&lt;string, object?&gt; or IList&lt;object?&gt;.
    /// Unsupported values are removed with a warning.</summary>
    public Func<IDictionary<string, object?>, IDictionary<string, object?>?>? BeforeSend { get; set; }
    public string? Release { get; set; }
    private string? environment;
    public string Environment { get => environment ?? "production"; set => environment = value; }
    internal DuckpanelOptions WithDefaults(string appVersion, string defaultEnvironment)
    {
        var copy = (DuckpanelOptions)MemberwiseClone();
        copy.AppVersion ??= appVersion;
        copy.environment ??= defaultEnvironment;
        return copy;
    }

    internal string? OsVersion { get; set; }
    internal string? DeviceModel { get; set; }
    internal string? Screen { get; set; }
    internal string? Platform { get; set; }
    internal Func<double>? MonotonicClock { get; set; }
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

public sealed partial class DuckpanelClient : IAsyncDisposable
{
    private static readonly object DefaultLock = new();
    private static DuckpanelClient? current;
    private static int warnedMissingGetters;

    public static DuckpanelClient? GetDefault(Action<string>? logger = null)
    {
        lock (DefaultLock)
            if (current != null) return current;
        try { (logger ?? Console.Error.WriteLine)("duckpanel: call Init first"); }
        catch (Exception) { }
        return null;
    }

    public const string DefaultEndpoint = "https://ingest.duckpanel.io";

    internal static string? ResolveEndpoint(object? value, Action<string> warn)
    {
        if (value is null || value is string blank && string.IsNullOrWhiteSpace(blank))
            return DefaultEndpoint;
        if (value is string text && Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && uri.IsWellFormedOriginalString()
            && uri.Query.Length == 0 && uri.Fragment.Length == 0)
            return text.TrimEnd('/');
        try { warn("duckpanel: invalid endpoint; expected an http(s) base URL without query or fragment"); }
        catch (Exception) { }
        return null;
    }

    public static DuckpanelClient? Init(string projectKey, DuckpanelOptions options)
    {
        lock (DefaultLock)
        {
            if (current != null)
            {
                current.Warn("duckpanel: already initialized");
                return current;
            }
            options ??= new();
            var endpoint = ResolveEndpoint(options.Endpoint, options.Logger);
            if (endpoint == null) return null;
            return current = new DuckpanelClient(projectKey, options, endpoint);
        }
    }

    private readonly Queue<Action> commands = new(4);
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly Task worker;
    private readonly List<TaskCompletionSource<bool>> saves = new();
    private Thread? owner;
    private readonly Storage storage;
    internal int FullWrites => storage.FullWrites;
    internal int JournalAppends => storage.JournalAppends;
    private readonly Transport transport;
    private readonly Action<string> logger;
    private readonly Ttl? lifetime;
    private readonly int threshold, limit, interval;
    private readonly Action<DuckpanelClient, bool>? nativeConsent;
    private readonly Action? nativeClose;
    private volatile bool closed;

    // Only the worker touches delivery state, including completion of HTTP attempts.
    private DeliveryState state = null!;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Random random = new();
    private readonly List<TaskCompletionSource<bool>> flushes = new();
    private long deadline = long.MaxValue;
    private long snapshotDeadline = long.MaxValue;
    private bool sending, dirty;
    private long? closeCutoff;

    internal DuckpanelClient(string projectKey, DuckpanelOptions options)
        : this(projectKey, options, ResolveEndpoint(options.Endpoint, options.Logger) ?? throw new ArgumentException(nameof(options))) { }

    private DuckpanelClient(string projectKey, DuckpanelOptions options, string endpoint)
    {
        options ??= new();
        projectKey ??= "";
        ownEndpoint = endpoint;
        networkName = options.NetworkName;
        logger = options.Logger;
        threshold = Clamp(options.FlushAt, 1, 500, "flush_at");
        limit = Clamp(options.MaxQueuedEvents, 100, 100000, "max_queued_events");
        interval = Clamp(options.FlushInterval.TotalMilliseconds, 1000, 600000, "flush_interval");
        utcNow = options.UtcNow;
        drainFrames = DrainFrames;
        monotonicClock = options.MonotonicClock ?? (() => clock.Elapsed.TotalMilliseconds);
        optedOut = options.OptOutByDefault;
        automatic = AutomaticProperties(options);
        release = options.Release;
        ConsoleEnabled = options.CaptureConsole;
        performance = options.Performance?.Copy() ?? new();
        sampleRate = ValidateRate(options.PerformanceSampleRate);
        HangThreshold = ValidateHangThreshold(options.HangThresholdMs);
        captureErrors = options.CaptureErrors;
        processId = options.ProcessId;
        inode = options.Inode;
        appRoot = options.AppRoot;
        exitRecord = options.ExitRecord;
        nativeConsent = options.NativeConsent;
        nativeClose = options.NativeClose;
        crashContext = options.CrashContext;
        awaitingRecovery = crashContext != null;
        nativeSampler = options.NativeSampler;
        HangErrorMs = ValidateHangError(options.HangErrorMs);
        beforeSend = options.BeforeSend;
        screenshotSource = options.AttachScreenshot ? options.ScreenshotSource : null;
        if (options.AttachScreenshot && screenshotSource == null)
            Warn("duckpanel: screenshots are not available here");
        attachOn = options.AttachOn;
        attachLogs = options.AttachLogs;
        mask = options.Mask;
        excludedScreens = options.NoScreenshotOn?.Where(name => name != null).ToArray() ?? Array.Empty<string>();
        noCaptureShown = options.NoCaptureShown;
        beforeAttachment = options.BeforeAttachment;
        environment = options.Environment;
        lifetime = Ttl.Validate(options.Ttl, utcNow(), Warn);
        storage = new Storage(projectKey, options.StorageDirectory, Warn);
        transport = new Transport(projectKey, endpoint, options.RequestTimeout, Warn);
        worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private int Clamp(double value, int min, int max, string name)
    {
        if (value < min || value > max) Warn($"duckpanel: {name} clamped to {min}..{max}");
        return (int)Math.Clamp(value, min, max);
    }

    private void Warn(string message)
    {
        try { logger(message); }
        catch (Exception) { /* A failing application logger must not stop delivery. */ }
    }

    // A hard kill can follow Track immediately. Wait only for the local write,
    // never for a response. Reentrant calls from a logger already run on the worker.
    private void Persist(Action command, bool eventOnly = false)
    {
        void Execute()
        {
            if (!eventOnly) dirty = true;
            try { command(); }
            catch (Exception) { Warn("duckpanel: cannot process input"); }
        }
        if (Thread.CurrentThread == owner)
        {
            Post(Execute);
            return;
        }
        var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Post(() => { Execute(); saves.Add(saved); })) saved.Task.GetAwaiter().GetResult();
    }

    private void Enqueue(JsonValue item)
    {
        if (state.Pending.Count == 0) deadline = clock.ElapsedMilliseconds + interval;
        storage.Append(state, item);
        snapshotDeadline = clock.ElapsedMilliseconds + 100;
        state.Pending.Enqueue(item);
        state.Trim(limit, held.Count == 0 ? null : id => held.Remove(id));
        if (state.Pending.Count >= threshold) Build();
    }

    private void Build()
    {
        state.Build(threshold);
        deadline = long.MaxValue;
        dirty = true;
    }

    public void Flush() => Post(Build);

    // Background callbacks must wait for the outbox write, but never for HTTP.
    internal void SaveAndFlush() => Persist(() => { DrainFrames(); EndWindow(); ReleaseReports(); Build(); });

    public Task FlushAsync()
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Post(() => { ReleaseReports(); Build(); flushes.Add(done); }) ? done.Task : worker;
    }

    public ValueTask DisposeAsync()
    {
        lock (commands)
        {
            if (!closed)
            {
                Post(() => { nativeClose?.Invoke(); DrainFrames(); EndWindow(); ReleaseReports(); Build(); closeCutoff = clock.ElapsedMilliseconds; });
                closed = true;
            }
        }
        return new ValueTask(worker);
    }

    private bool Post(Action command, bool completion = false)
    {
        lock (commands)
        {
            if (closed && !completion) return false;
            commands.Enqueue(command);
            if (signal.CurrentCount == 0) signal.Release();
            return true;
        }
    }

    private void Run()
    {
        owner = Thread.CurrentThread;
        state = storage.Load(limit);
        state.Sample ??= new Random().NextDouble();
        sampled = state.Sample < sampleRate;
        state.AnonymousId ??= state.DistinctId;
        optedOut = state.OptedOut ?? optedOut;
        nativeConsent?.Invoke(this, !optedOut);
        if (optedOut) ClearPending();
        state.Trim(limit);
        Build();
        storage.Save(state);
        dirty = false;
        ready.SetResult(true);
        while (true)
        {
            // Coalesce writes during bursts, but bound each turn so timers still run.
            for (int i = 0; i < 512; i++)
            {
                Action command;
                lock (commands)
                {
                    if (commands.Count == 0) break;
                    command = commands.Dequeue();
                }
                command();
            }
            long summaryDeadline = Math.Min(CheckWindow(), ReleaseReports(expiredOnly: true));
            if (clock.ElapsedMilliseconds >= deadline) Build();
            if (dirty || clock.ElapsedMilliseconds >= snapshotDeadline)
            {
                if (storage.Save(state))
                {
                    if (clearPrevious) DeleteNative("native.prev");
                    if (clearHang && hang == null) DeleteNative("hang.json");
                    if (clearPrevious && processId != null) DeleteNative("crash-mark");
                    if (markFatal) MarkFatal();
                    clearPrevious = clearHang = false;
                }
                snapshotDeadline = long.MaxValue;
                dirty = false;
            }
            // Check after serialization on this client's worker, including SDK batches.
            if (Json.MissingGetters)
            {
                Json.MissingGetters = false;
                if (Interlocked.Exchange(ref warnedMissingGetters, 1) == 0)
                    Warn("duckpanel: an object's properties were removed by code stripping; pass a Dictionary<string, object> or keep the type in link.xml");
            }
            foreach (var saved in saves) saved.TrySetResult(true);
            saves.Clear();

            long next = Math.Min(summaryDeadline, Math.Min(deadline, snapshotDeadline));
            next = Math.Min(next, CheckUploads());
            // The platform rotates its files before calling RecoverNative.
            if (awaitingRecovery && !closed && flushes.Count == 0 && state.Outbox.Count > 0)
            {
                signal.Wait();
                continue;
            }
            if (!sending)
            {
                var now = closeCutoff ?? clock.ElapsedMilliseconds;
                var batch = state.Outbox.FirstOrDefault(b => b.Due <= now);
                if (batch != null)
                {
                    sending = true;
                    _ = AttemptAsync(batch);
                }
                else
                {
                    foreach (var done in flushes) done.TrySetResult(true);
                    flushes.Clear();
                    if (closeCutoff.HasValue) break;
                    foreach (var entry in state.Outbox) next = Math.Min(next, entry.Due);
                }
            }
            lock (commands) if (commands.Count > 0) continue;
            signal.Wait((int)Math.Clamp(next - clock.ElapsedMilliseconds, 0, int.MaxValue));
        }
        ClearAttachments();
        uploading?.Dispose();
        transport.Dispose();
        signal.Dispose();
    }

    private static bool Retry(int status) => status is 0 or 429 or >= 500 and < 600;

    private long RetryDelay(int attempts) =>
        (long)(Math.Min(300000, 1000 * Math.Pow(2, attempts)) * (0.8 + random.NextDouble() * 0.4));

    private async Task AttemptAsync(Batch batch)
    {
        var (status, answer) = await transport.BatchAsync(batch.Body, batch.Attachments.Any(held.ContainsKey)).ConfigureAwait(false);
        Post(() =>
        {
            sending = false;
            if (!state.Outbox.Contains(batch)) return;
            dirty = true;
            if (!Retry(status))
            {
                state.Outbox.Remove(batch);
                Answer(batch, answer);
            }
            else
            {
                batch.Due = clock.ElapsedMilliseconds + RetryDelay(batch.Attempts++);
            }
        }, completion: true);
    }
}
