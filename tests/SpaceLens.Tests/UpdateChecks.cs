using SpaceLens.Updates;

internal static class UpdateChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "SpaceLens-update-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var settings = new UpdateSettings(Path.Combine(root, "settings.json"));
            var backend = new FakeUpdater();
            var service = new UpdateService(backend, settings);
            check(service.Automatic, "automatic updates default to enabled");
            service.SetAutomatic(false);
            var reloaded = new UpdateSettings(Path.Combine(root, "settings.json")); reloaded.Load();
            await service.CheckAsync();
            check(!reloaded.Automatic && backend.Checks == 0, "disabled preference persists and prevents automatic network checks");
            await service.CheckAsync(manual: true);
            check(backend.Downloads == 1 && backend.Applies == 0 && service.Status.Contains("关闭后更新"), "manual check stages update without restarting a running app");
            service.PrepareForExit(); service.PrepareForExit();
            check(backend.Applies == 1, "prepared update is scheduled exactly once on actual exit");

            backend = new FakeUpdater(); service = new(backend, new(Path.Combine(root, "second.json")));
            await service.CheckAsync();
            service.SetAutomatic(false); service.PrepareForExit();
            check(backend.Applies == 0, "turning automatic updates off also prevents applying a staged update on exit");

            backend = new FakeUpdater { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            service = new(backend, new(Path.Combine(root, "third.json")));
            var running = service.CheckAsync();
            await service.CheckAsync(manual: true);
            check(backend.Checks == 1 && service.Busy, "overlapping checks do not start duplicate downloads");
            service.SetAutomatic(false);
            await running;
            service.PrepareForExit();
            check(!service.Busy && backend.PendingVersion is null && backend.Applies == 0, "disabling during download cancels it and does not schedule installation");

            backend = new FakeUpdater { Failure = new IOException("network failure") }; service = new(backend, new(Path.Combine(root, "fourth.json")));
            await service.CheckAsync(); service.PrepareForExit();
            check(!service.Busy && backend.Applies == 0 && service.Status.Contains("下载失败"), "failed download remains non-blocking and never schedules replacement");

            foreach (var error in new Exception[] { new InvalidDataException(), new Velopack.Exceptions.ChecksumFailedException("fixture") })
            {
                backend = new FakeUpdater { Failure = error };
                service = new(backend, new(Path.Combine(root, "checksum.json")));
                await service.CheckAsync(); service.PrepareForExit();
                check(backend.Applies == 0 && service.Status.Contains("校验失败") && !service.Status.Contains("保留"),
                    "invalid package reports verification failure without promising resumable progress");
            }

            backend = new FakeUpdater { PendingVersion = "1.2.0" }; service = new(backend, new(Path.Combine(root, "fifth.json")));
            await service.CheckAsync(); service.PrepareForExit();
            check(backend.Checks == 1 && backend.Downloads == 0 && backend.Applies == 1, "startup checks server even with a verified pending package and reuses that package");

            backend = new FakeUpdater { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            service = new(backend, new(Path.Combine(root, "sixth.json")));
            running = service.CheckAsync(); service.PrepareForExit(); await running;
            check(backend.Applies == 0 && backend.PendingVersion is null, "exit during an incomplete download leaves the running version intact");

            foreach (bool disable in new[] { false, true })
            {
                backend = new FakeUpdater();
                service = new(backend, new(Path.Combine(root, $"recheck-{disable}.json")));
                await service.CheckAsync();
                backend.CheckGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                running = service.CheckAsync();
                check(service.Busy && !running.IsCompleted && backend.Downloads == 1, "second metadata check has not begun another download");
                if (disable) service.SetAutomatic(false);
                service.PrepareForExit(); service.PrepareForExit(); await running;
                check(backend.Applies == (disable ? 0 : 1), disable
                    ? "disabling during a recheck disarms the existing package"
                    : "exit during a metadata recheck still applies the previously verified package once");
            }

            backend = new FakeUpdater { PendingVersion = "1.2.0", CheckGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            service = new(backend, new(Path.Combine(root, "existing.json")));
            running = service.CheckOnStartupAsync(); service.PrepareForExit(); await running;
            check(backend.Applies == 1 && backend.Downloads == 0, "a package prepared in the previous session survives exit during startup check");

            backend = new FakeUpdater();
            service = new(backend, new(Path.Combine(root, "replace.json")));
            await service.CheckAsync();
            backend.Offer = "1.3.0"; backend.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            running = service.CheckAsync();
            check(service.Busy && backend.Downloads == 2, "a newer offer has begun replacing the previous package");
            service.PrepareForExit(); await running;
            check(backend.Applies == 0, "exit during a replacement download does not race the package writer");

            backend = new FakeUpdater { PendingVersion = "1.2.0", Offer = "1.3.0", Failure = new InvalidDataException() };
            service = new(backend, new(Path.Combine(root, "bad-replacement.json")));
            await service.CheckAsync(); service.PrepareForExit();
            check(backend.Applies == 0 && service.Status.Contains("校验失败"), "failed replacement cannot re-arm an older package");

            File.WriteAllText(Path.Combine(root, "corrupt.json"), "bad json");
            service = new(new FakeUpdater(), new(Path.Combine(root, "corrupt.json")));
            check(!service.Automatic, "corrupt preferences do not silently re-enable automatic updates");

            backend = new FakeUpdater(); service = new(backend, new(Path.Combine(root, "startup.json")));
            var states = new List<string>(); service.Changed += () => states.Add(service.Status);
            await service.CheckOnStartupAsync(); await service.CheckOnStartupAsync();
            check(backend.Checks == 1 && states.Any(s => s.Contains("50%")), "first rendered session checks once and exposes download progress");
            var nextSession = new UpdateService(backend, new(Path.Combine(root, "startup.json")));
            await nextSession.CheckOnStartupAsync();
            check(backend.Checks == 2, "each new application session checks again even when a package is already ready");
            service = new(new FakeUpdater(), new(Path.Combine(root, "settings.json")));
            await service.CheckOnStartupAsync();
            check(!service.Busy && !service.Automatic, "startup continues to respect the saved automatic-update switch");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class FakeUpdater : IReleaseUpdater
    {
        public bool Available => true;
        public string CurrentVersion => "1.1.0";
        public string? PendingVersion { get; set; }
        public int Checks, Downloads, Applies;
        public Exception? Failure;
        public string Offer = "1.2.0";
        public event Action<int>? DownloadProgressChanged;
        public TaskCompletionSource? Gate, CheckGate;
        public async Task<string?> CheckAsync(CancellationToken cancellation)
        {
            Checks++;
            if (CheckGate is not null) await CheckGate.Task.WaitAsync(cancellation);
            return Offer;
        }
        public async Task DownloadAsync(CancellationToken cancellation)
        {
            Downloads++;
            DownloadProgressChanged?.Invoke(50);
            if (Failure is not null) throw Failure;
            if (Gate is not null) await Gate.Task.WaitAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
            PendingVersion = Offer;
        }
        public void ApplyOnExit() => Applies++;
    }
}
