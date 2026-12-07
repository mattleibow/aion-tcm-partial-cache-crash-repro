# Aion Interrupted `tcm_tf` Cache Compilation Crash Repro (`0xC0000409`)

Minimal standalone C# console repro demonstrating how an interrupted Text Content Moderation (`tcmapi.dll` / `tcm_tf.quant.onnxe`) NPU compilation leaves orphaned partial cache files (`tcm_tf.quant.onnxe.cache` + `.tcm-build.lock`) in `C:\ProgramData\Aion Instruct Preview\Cache\<ver>\<EP>\<arch>` that are **not** tracked by `IsApiCacheReady`, causing every subsequent `LanguageModel.CreateAsync()` launch to crash natively with **`0xC0000409`** — plus a `TcmCacheGuard` pre-flight check demonstrating the fix.

## Root Cause

1. `.aion-instruct-preview-cache-state.log` (`IsApiCacheReady`) tracks and invalidates partial builds for the 6 Muffin/Domino models:
   - `muffin_ctx`
   - `muffin_domino_draft_accepted_context`
   - `muffin_domino_draft_context`
   - `muffin_domino_draft_generator`
   - `muffin_iter`
   - `muffin_ver`
2. However, `tcmapi.dll` compiles `tcm_tf.quant.onnxe` (`92.39 MB`) into the **same** `C:\ProgramData\Aion Instruct Preview\Cache\1.1.0.2\VitisAI\x64` directory using a separate `.tcm-build.lock` file, writing `tcm_tf.quant.onnxe.cache` and `tcm_tf.quant.onnxe.onnx_VITISAI.bin` directly to their final filenames rather than atomically renaming on completion.
3. If the host process is terminated while `tcm_tf` is compiling (for example during a timeout or cancellation), `.tcm-build.lock` (`0 bytes`), a truncated `tcm_tf.quant.onnxe.cache` (`35,081 bytes`), and a partial `tcm_tf.quant.onnxe.onnx_VITISAI.bin` (`1,115,648 bytes`) remain on disk.
4. On every subsequent launch, `IsApiCacheReady` logs `cache hit` (because all 6 `muffin_*` models succeeded), and `tcmapi.dll` attempts to load the truncated `tcm_tf.quant.onnxe.cache`, crashing the process with **`0xC0000409`**:
   ```text
   Aion Instruct Preview: selected EP=VitisAI, Device=NPU, reason=catalog-certified, provider=VitisAIExecutionProvider
   F... custom_op.cpp:664] waic_model_runner_create failed: invalid unordered_map<K, T> key
   ```

## Suggested SDK Fix & Consumer Workaround

- **In the SDK (`tcmapi.dll` / `cacheapi.dll`)**: Write compiled TCM cache files to temporary `.building-*` paths and atomically rename them only after compilation succeeds (just as `ReleaseParts.ps1` does for MSIX joining), and include `tcm_tf` in `IsApiCacheReady` partial-build invalidation when an unlocked `.tcm-build.lock` is left behind.
- **Consumer pre-flight workaround (`TcmCacheGuard` in `Program.cs`)**: Before calling `LanguageModel.CreateAsync()`, check whether `.tcm-build.lock` exists without an active `FileShare.None` holder (or `tcm_tf.quant.onnxe.cache` is truncated) and delete the stale partial TCM artifacts.

## Steps to Run

```powershell
# 1. Safe sandbox demonstration of the poisoned TCM cache layout and TcmCacheGuard repair
.\Run.ps1 -Mode SandboxDemo

# 2. Inspect this machine's C:\ProgramData\Aion Instruct Preview\Cache state
.\Run.ps1 -Mode Inspect

# 3. Clean up orphaned partial TCM artifacts on this machine if present
.\Run.ps1 -Mode RepairSystemCache
```
