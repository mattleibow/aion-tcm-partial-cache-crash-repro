using System.Text;

internal static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string mode = GetArg(args, "--mode") ?? "sandbox-demo";

        return mode.ToLowerInvariant() switch
        {
            "inspect" => InspectSystemCache(),
            "sandbox-demo" => RunSandboxDemo(),
            "repair-system-cache" => RepairSystemCache(),
            _ => FailUsage(mode)
        };
    }

    private static int InspectSystemCache()
    {
        string cacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Aion Instruct Preview", "Cache");

        Console.WriteLine($"=== Inspecting Aion ProgramData Cache ({cacheRoot}) ===");
        if (!Directory.Exists(cacheRoot))
        {
            Console.WriteLine("Cache root does not exist yet.");
            return 0;
        }

        foreach (string stateLog in Directory.GetFiles(cacheRoot, ".aion-instruct-preview-cache-state.log", SearchOption.AllDirectories))
        {
            string epArchDir = Path.GetDirectoryName(stateLog)!;
            Console.WriteLine($"\nCache folder: {epArchDir}");
            string[] lines = File.ReadAllLines(stateLog);
            foreach (string line in lines.TakeLast(12))
                Console.WriteLine($"  [state.log] {line}");

            bool tracksTcm = lines.Any(l => l.Contains("tcm", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"  [check] .aion-instruct-preview-cache-state.log tracks 'tcm_tf': {tracksTcm} (only tracks the 6 muffin_* models!)");

            var diag = TcmCacheGuard.Inspect(epArchDir);
            Console.WriteLine($"  [check] .tcm-build.lock present   : {diag.HasBuildLock} (lockedByActiveProcess={diag.IsLockHeldByProcess})");
            Console.WriteLine($"  [check] tcm_tf.quant.onnxe.cache  : {(diag.CacheLength.HasValue ? $"{diag.CacheLength.Value:N0} bytes" : "absent")}");
            Console.WriteLine($"  [check] tcm_tf.quant.onnxe...bin  : {(diag.VitisBinLength.HasValue ? $"{diag.VitisBinLength.Value:N0} bytes" : "absent")}");
            Console.WriteLine($"  [check] Poisoned partial TCM state: {diag.IsCorruptPartialState} ({diag.Reason})");
        }

        return 0;
    }

    private static int RunSandboxDemo()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "aion-tcm-repro-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            Console.WriteLine($"=== Demonstrating Interrupted TCM Cache State & Pre-Flight Fix in Sandbox ({tempDir}) ===");

            // 1. Reproduce exact disk layout observed when a process terminates during tcmapi.dll compilation
            // after all 6 muffin_* models already succeeded:
            File.WriteAllText(Path.Combine(tempDir, ".aion-instruct-preview-cache-state.log"),
                """
                2026-12-07T19:42:18Z Aion Instruct Preview: cache hit, path=C:\ProgramData\Aion Instruct Preview\Cache\1.1.0.2\VitisAI\x64, key=1.1.0.2+VitisAI+x64
                  IsApiCacheReady aggregate PsResult=0 (Success)
                    muffin_ctx = 0 (Success)
                    muffin_domino_draft_accepted_context = 0 (Success)
                    muffin_domino_draft_context = 0 (Success)
                    muffin_domino_draft_generator = 0 (Success)
                    muffin_iter = 0 (Success)
                    muffin_ver = 0 (Success)
                """);

            // Orphaned 0-byte .tcm-build.lock + truncated 35,081-byte tcm_tf.quant.onnxe.cache + partial .bin
            File.WriteAllBytes(Path.Combine(tempDir, ".tcm-build.lock"), []);
            File.WriteAllBytes(Path.Combine(tempDir, "tcm_tf.quant.onnxe.cache"), new byte[35_081]);
            File.WriteAllBytes(Path.Combine(tempDir, "tcm_tf.quant.onnxe.onnx_VITISAI.bin"), new byte[1_115_648]);

            var before = TcmCacheGuard.Inspect(tempDir);
            Console.WriteLine($"[before fix] IsApiCacheReady (muffin_* only) = true, but TcmCacheGuard.IsCorruptPartialState = {before.IsCorruptPartialState}");
            Console.WriteLine($"             Reason: {before.Reason}");
            Console.WriteLine("             (Without repair, LanguageModel.CreateAsync() crashes natively with 0xC0000409:");
            Console.WriteLine("              F... custom_op.cpp:664] waic_model_runner_create failed: invalid unordered_map<K, T> key)");

            // 2. Apply pre-flight fix
            int removed = TcmCacheGuard.RepairIfIncomplete(tempDir, Console.Out);
            var after = TcmCacheGuard.Inspect(tempDir);
            Console.WriteLine($"[after fix]  Removed {removed} stale partial TCM artifact(s); IsCorruptPartialState = {after.IsCorruptPartialState} ({after.Reason})");

            return before.IsCorruptPartialState && !after.IsCorruptPartialState ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static int RepairSystemCache()
    {
        string cacheRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Aion Instruct Preview", "Cache");
        if (!Directory.Exists(cacheRoot))
        {
            Console.WriteLine("No Aion ProgramData cache directory present.");
            return 0;
        }

        int totalRemoved = 0;
        foreach (string stateLog in Directory.GetFiles(cacheRoot, ".aion-instruct-preview-cache-state.log", SearchOption.AllDirectories))
        {
            string dir = Path.GetDirectoryName(stateLog)!;
            totalRemoved += TcmCacheGuard.RepairIfIncomplete(dir, Console.Out);
        }

        Console.WriteLine($"Repair complete. Removed {totalRemoved} orphaned partial TCM file(s).");
        return 0;
    }

    private static int FailUsage(string mode)
    {
        Console.Error.WriteLine($"Unknown --mode '{mode}'. Expected 'sandbox-demo', 'inspect', or 'repair-system-cache'.");
        return 2;
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }
}

internal sealed record TcmCacheInspection(
    bool HasBuildLock,
    bool IsLockHeldByProcess,
    long? CacheLength,
    long? VitisBinLength,
    bool IsCorruptPartialState,
    string Reason);

internal static class TcmCacheGuard
{
    // Compiled VitisAI / QNN EP context caches for tcm_tf.quant.onnxe (92.39 MB input model)
    // are several megabytes when complete; an interrupted build leaves an orphaned .tcm-build.lock
    // alongside a ~35 KB truncated tcm_tf.quant.onnxe.cache.
    private const long MinimumCompleteTcmCacheBytes = 512 * 1024;

    public static TcmCacheInspection Inspect(string epArchCacheDir)
    {
        string lockPath = Path.Combine(epArchCacheDir, ".tcm-build.lock");
        string cachePath = Path.Combine(epArchCacheDir, "tcm_tf.quant.onnxe.cache");
        string binPath = Path.Combine(epArchCacheDir, "tcm_tf.quant.onnxe.onnx_VITISAI.bin");

        bool hasLock = File.Exists(lockPath);
        bool lockHeld = hasLock && IsFileLockedByAnotherProcess(lockPath);
        long? cacheLen = File.Exists(cachePath) ? new FileInfo(cachePath).Length : null;
        long? binLen = File.Exists(binPath) ? new FileInfo(binPath).Length : null;

        if (lockHeld)
            return new TcmCacheInspection(true, true, cacheLen, binLen, false, "Active TCM build in progress (lock held)");

        if (hasLock && (cacheLen.HasValue || binLen.HasValue))
        {
            return new TcmCacheInspection(
                true, false, cacheLen, binLen, true,
                $"Orphaned .tcm-build.lock (not held by any process) with partial TCM artifacts (cache={cacheLen ?? 0}B, bin={binLen ?? 0}B)");
        }

        if (cacheLen.HasValue && cacheLen.Value < MinimumCompleteTcmCacheBytes)
        {
            return new TcmCacheInspection(
                hasLock, false, cacheLen, binLen, true,
                $"Truncated tcm_tf.quant.onnxe.cache ({cacheLen.Value} bytes < {MinimumCompleteTcmCacheBytes} bytes)");
        }

        if (binLen.HasValue && !cacheLen.HasValue)
        {
            return new TcmCacheInspection(
                hasLock, false, null, binLen, true,
                "Orphaned tcm_tf.quant.onnxe.onnx_VITISAI.bin without tcm_tf.quant.onnxe.cache");
        }

        return new TcmCacheInspection(hasLock, false, cacheLen, binLen, false, "Clean");
    }

    public static int RepairIfIncomplete(string epArchCacheDir, TextWriter log)
    {
        var info = Inspect(epArchCacheDir);
        if (!info.IsCorruptPartialState)
            return 0;

        log.WriteLine($"[TcmCacheGuard] Detected incomplete TCM cache in '{epArchCacheDir}': {info.Reason}");
        int removed = 0;
        foreach (string file in new[]
        {
            ".tcm-build.lock",
            "tcm_tf.quant.onnxe.cache",
            "tcm_tf.quant.onnxe.onnx_VITISAI.bin"
        })
        {
            string full = Path.Combine(epArchCacheDir, file);
            if (File.Exists(full))
            {
                File.Delete(full);
                removed++;
                log.WriteLine($"[TcmCacheGuard] Removed '{full}'");
            }
        }
        return removed;
    }

    private static bool IsFileLockedByAnotherProcess(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }
}
