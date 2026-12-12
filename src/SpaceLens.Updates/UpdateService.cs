namespace SpaceLens.Updates;

/// <summary>Stages updates without restarting a running app. Call PrepareForExit only on actual app exit.</summary>
public sealed class UpdateService
{
    private readonly IReleaseUpdater updater;
    private readonly UpdateSettings settings;
    private readonly object gate = new();
    private CancellationTokenSource? operation;
    private bool busy, closing;
    private bool startupChecked;
    private string? downloadingVersion, readyVersion;
    private int generation;
    public string Status { get; private set; } = "尚未检查更新";
    public bool Automatic => settings.Automatic;
    public bool Available => updater.Available;
    public bool Busy { get { lock (gate) return busy; } }
    public string Version => updater.CurrentVersion;
    public event Action? Changed;

    public UpdateService(IReleaseUpdater updater, UpdateSettings settings)
    {
        this.updater = updater; this.settings = settings;
        settings.Load();
        updater.DownloadProgressChanged += percent =>
        {
            lock (gate)
            {
                if (closing || !busy || operation?.IsCancellationRequested != false || downloadingVersion is null) return;
                Status = $"正在后台下载 {downloadingVersion} · {percent}%";
            }
            Changed?.Invoke();
        };
        if (!Available) Status = "此版本未打包，请使用正式发布版";
        else if (!Automatic) Status = "自动更新已关闭";
    }

    public Task CheckOnStartupAsync()
    {
        lock (gate)
        {
            if (startupChecked) return Task.CompletedTask;
            startupChecked = true;
        }
        return CheckAsync();
    }

    public void SetAutomatic(bool enabled)
    {
        settings.Save(enabled); // A failed save must not pretend the preference was persisted.
        lock (gate)
        {
            generation++;
            operation?.Cancel();
            if (!enabled) readyVersion = null;
        }
        SetStatus(enabled ? "自动更新已开启" : "自动更新已关闭");
    }

    public async Task CheckAsync(bool manual = false)
    {
        CancellationTokenSource cancellation;
        int version;
        lock (gate)
        {
            if (closing || busy || !Available || (!manual && !Automatic)) return;
            busy = true; version = generation;
            operation = cancellation = new CancellationTokenSource();
        }
        bool writingPackage = false;
        try
        {
            // A metadata refresh leaves a verified package usable, even on the first
            // check of a session that was interrupted after the preceding download.
            string? existing = updater.PendingVersion;
            lock (gate)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                readyVersion = existing;
            }
            SetStatus("正在检查更新…");
            string? next = await updater.CheckAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (updater.PendingVersion is { } pending && (next is null || next == pending))
            {
                Ready(pending, version);
                return;
            }
            lock (gate)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                // Disarm the previous version before Velopack starts modifying packages.
                readyVersion = null;
                downloadingVersion = next;
                writingPackage = next is not null;
            }
            if (next is null) { SetStatus("已是最新版本"); return; }
            SetStatus($"正在后台下载 {next}…");
            await updater.DownloadAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (updater.PendingVersion != next) throw new IOException("更新包未就绪。");
            Ready(next, version);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { /* Exit or a setting change owns the status. */ }
        catch (Exception ex)
        {
            // Update failures never interrupt scanning or process monitoring.
            System.Diagnostics.Debug.WriteLine(ex);
            if (cancellation.IsCancellationRequested) return;
            if (!writingPackage && readyVersion is { } pending) Ready(pending, version);
            else if (!writingPackage) SetStatus("检查更新失败，请稍后重试");
            else if (ex is InvalidDataException or Velopack.Exceptions.ChecksumFailedException)
                SetStatus("更新包校验失败，未安装，请稍后重试");
            else SetStatus("更新下载失败，请稍后重试");
        }
        finally
        {
            lock (gate) { busy = false; operation = null; downloadingVersion = null; }
            cancellation.Dispose();
            Changed?.Invoke();
        }
    }

    private void Ready(string version, int expectedGeneration)
    {
        lock (gate)
        {
            if (closing || generation != expectedGeneration) return;
            readyVersion = version;
            downloadingVersion = null;
        }
        SetStatus($"{version} 已下载，关闭后更新");
    }

    public void PrepareForExit()
    {
        string? apply;
        lock (gate)
        {
            if (closing) return;
            closing = true; generation++;
            apply = readyVersion;
            operation?.Cancel();
        }
        if (apply is null) return;
        try { if (updater.PendingVersion == apply) updater.ApplyOnExit(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); } // Keep the existing app usable.
    }

    private void SetStatus(string value) { Status = value; Changed?.Invoke(); }
}
