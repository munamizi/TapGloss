using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WindowsLookup;

internal enum EditorCopySelection
{
    Unknown,
    Confirmed,
    Empty,
    Ambiguous,
}

/// <summary>通过剪贴板读取选区、复制译文或将译文粘贴回来源窗口。</summary>
public static partial class ClipboardFallback
{
    private const uint UnicodeText = 13;
    private const uint BitmapFormat = 2;
    private const uint DibFormat = 8;
    private const uint DibV5Format = 17;
    private const int MaxClipboardBytes = 128 * 1024 * 1024;
    private const int MaxEditorMetadataBytes = 256 * 1024;
    private const string VisualStudioLineTag = "VisualStudioEditorOperationsLineCutCopyClipboardTag";
    private const string ChromiumWebCustomData = "Chromium Web Custom MIME Data Format";
    private const string VsCodeEditorData = "vscode-editor-data";
    private const uint RootWindow = 2;
    private const uint RootOwnerWindow = 3;
    private const uint InputKeyboard = 1;
    private const uint KeyExtended = 1;
    private const uint KeyUp = 2;
    private const ushort Control = 0x11;
    private const ushort InsertKey = 0x2D;
    private const ushort CopyKey = 0x43;
    private const ushort EscapeKey = 0x1B;
    private const ushort MenuMaskKey = 0xe8;
    private static readonly int[] TriggerKeys = [0x10, 0x11, 0x12, 0x5B, 0x5C, 0x54, 0x52, CopyKey, InsertKey, EscapeKey, PasteKey];
    private const int MaxRibbonDismissAttempts = 2;
    private static readonly TimeSpan CopyFocusBudget = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan CopyFocusStability = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan RibbonDismissInterval = TimeSpan.FromMilliseconds(120);
    private static readonly HashSet<string> TerminalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "WindowsTerminalPreview", "OpenConsole", "conhost", "cmd", "powershell", "pwsh",
        "mintty", "wezterm-gui", "alacritty", "kitty", "ConEmu", "ConEmu64", "Tabby", "Hyper", "putty",
        "FluentTerminal", "Cmder", "MobaXterm", "Xshell", "XshellCore", "SecureCRT", "ttermpro", "wsl", "bash", "zsh", "fish",
        "WindTerm", "FinalShell", "electerm", "Termius", "warp", "rio", "ghostty", "Wave",
    };
    private static readonly HashSet<string> VsCodeEditors = new(StringComparer.OrdinalIgnoreCase)
    {
        "Code", "Code - Insiders", "VSCodium", "Cursor", "Windsurf", "Antigravity",
    };
    private static readonly HashSet<string> LineCopyEditors = new(StringComparer.OrdinalIgnoreCase)
    {
        "devenv", "sublime_text",
        "idea", "idea64", "webstorm", "webstorm64", "rider", "rider64", "clion", "clion64",
        "datagrip", "datagrip64", "goland", "goland64", "phpstorm", "phpstorm64", "studio64",
    };
    private static readonly TimeSpan ClipboardBudget = TimeSpan.FromMilliseconds(2400);
    private static readonly TimeSpan UnownedCopyWindow = TimeSpan.FromMilliseconds(200);
    private static readonly HashSet<string> SnapshotFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "HTML Format", "text/html", "Rich Text Format", "Rich Text Format Without Objects", "text/rtf",
        "PNG", "image/png", "JFIF", "image/jpeg", "GIF", "image/gif",
        "UniformResourceLocator", "UniformResourceLocatorW", VisualStudioLineTag, ChromiumWebCustomData,
    };
    private static readonly HashSet<string> PrivacyFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard", "ExcludeClipboardContentFromMonitorProcessing",
    };
    private static readonly SemaphoreSlim ClipboardGate = new(1);

    /// <summary>
    /// 将译文作为独立的 Unicode 文本写入 Windows 剪贴板。
    ///
    /// 步骤：
    ///     1. 等取词或上一次写入释放剪贴板操作权。
    ///     2. 打开剪贴板，被占用时最多重试三次，间隔 15 毫秒。
    ///     3. 写入文本并把内存交给 Windows，应用退出后也能粘贴。
    /// Args:
    ///     clipboardWindow - 可作为剪贴板所有者的窗口句柄，必须在写入结束前保持有效
    ///     text - 要写入的非空译文，可包含换行
    ///     cancellationToken - 取消等待和重试，开始写入后完成本次操作
    /// Returns:
    ///     bool - 成功写入时为 true，窗口无效、文本无法写入或剪贴板持续被占用时为 false。
    /// </summary>
    public static Task<bool> CopyTextAsync(nint clipboardWindow, string text, CancellationToken cancellationToken = default) =>
        _copyTextAsync(clipboardWindow, text, cancellationToken, _tryWriteUnicodeText);

    // 取词恢复和用户主动复制共用一把锁，锁内尝试打开并写入剪贴板。
    internal static Task<bool> _copyTextAsync(nint clipboardWindow, string text, CancellationToken token,
        Func<nint, string, bool?> tryWrite)
    {
        if (clipboardWindow == 0 || string.IsNullOrEmpty(text) || text.Contains('\0'))
        {
            return Task.FromResult(false);
        }

        return Task.Run(async () =>
        {
            await ClipboardGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                for (int attempt = 0; attempt <= 3; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    if (tryWrite(clipboardWindow, text) is bool copied)
                    {
                        return copied;
                    }
                    if (attempt < 3)
                    {
                        await Task.Delay(15, token).ConfigureAwait(false);
                    }
                }
                return false;
            }
            finally
            {
                ClipboardGate.Release();
            }
        });
    }

    // 无法打开时返回 null 供调用方重试；打开和关闭在同一线程完成。
    private static bool? _tryWriteUnicodeText(nint window, string text)
    {
        if (!_openClipboard(window))
        {
            return null;
        }
        try
        {
            return _writeUnicodeText(text, _emptyClipboard, _setClipboardData);
        }
        finally
        {
            _closeClipboard();
        }
    }

    // 先统一换行并准备带终止符的内存，再写入剪贴板并将句柄交给 Windows。
    internal static bool _writeUnicodeText(string text, Func<bool> empty, Func<uint, nint, nint> set)
    {
        text = text.ReplaceLineEndings("\r\n");
        int terminator = checked(text.Length * sizeof(char));
        nint memory = _globalAlloc(2, (nuint)terminator + sizeof(char));
        if (memory == 0)
        {
            return false;
        }

        try
        {
            nint data = _globalLock(memory);
            if (data == 0)
            {
                return false;
            }
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, data, text.Length);
                Marshal.WriteInt16(data, terminator, 0);
            }
            finally
            {
                _globalUnlock(memory);
            }

            if (!empty() || set(UnicodeText, memory) == 0 && set(UnicodeText, memory) == 0)
            {
                return false;
            }
            memory = 0;
            return true;
        }
        finally
        {
            if (memory != 0)
            {
                _globalFree(memory);
            }
        }
    }

    // 为查词限时，已开始的复制仍由后台收尾，其间不允许另一笔操作改动剪贴板。
    internal static async Task<SelectionCapture> _withClipboardBudgetAsync(
        Func<CancellationToken, Task<SelectionCapture>> action, CancellationToken cancellationToken,
        string shortcutLabel = "Alt+T", Func<SelectionCapture, LookupReason, SelectionCapture>? recordFailure = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ClipboardGate.Wait(0))
        {
            var busy = new SelectionCapture(CaptureStatus.Unavailable, Detail: "上一笔剪贴板操作尚未结束，请稍后重试。");
            return recordFailure?.Invoke(busy, LookupReason.CaptureBusy) ?? busy;
        }

        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ClipboardBudget);
        CancellationToken token = deadline.Token;
        Task<SelectionCapture> attempt = Task.Run(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                return await action(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new SelectionCapture(CaptureStatus.Unavailable);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("剪贴板取词结束（{0}）。", ex.GetType().Name);
                var failed = new SelectionCapture(CaptureStatus.Unavailable, Detail: "剪贴板读取失败，请重试。");
                return recordFailure?.Invoke(failed, LookupReason.ClipboardFallback) ?? failed;
            }
            finally
            {
                ClipboardGate.Release();
            }
        });

        try
        {
            SelectionCapture result = await attempt.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var timeout = new SelectionCapture(CaptureStatus.Unavailable, Detail: $"剪贴板处理超时，请稍后再按 {shortcutLabel}。");
            return recordFailure?.Invoke(timeout, LookupReason.ClipboardTimeout) ?? timeout;
        }
        finally
        {
            if (attempt.IsCompleted)
            {
                deadline.Dispose();
            }
            else
            {
                _ = _disposeAfterAsync(attempt, deadline);
            }
        }
    }

    // 外层已经结束等待，后台收尾结束后再释放仍在使用的令牌源。
    private static async Task _disposeAfterAsync(Task attempt, CancellationTokenSource deadline)
    {
        try
        {
            await attempt.ConfigureAwait(false);
        }
        finally
        {
            deadline.Dispose();
        }
    }

    // 退出进程前等待后台操作关闭剪贴板并释放临时备份。
    internal static async Task _waitForIdleAsync()
    {
        await ClipboardGate.WaitAsync().ConfigureAwait(false);
        ClipboardGate.Release();
    }

    // 松键后恢复并复查编辑焦点，再按需备份剪贴板和发送一次复制。
    internal static async Task<SelectionCapture> _captureAsync(nint sourceWindow, nint clipboardWindow,
        CancellationToken cancellationToken, nint sourceFocus = 0, bool quickProbe = false,
        Func<CancellationToken, Task<SelectionCapture>>? recheckFocus = null, bool requireFocusRecheck = false,
        SelectionCapture? automationCapture = null)
    {
        long startedAt = Stopwatch.GetTimestamp();
        var recovery = new CopyFocusRecovery();
        bool recorded = false;
        // 本次复制一旦识别到终端，后续焦点复查只能保留终端标记。
        bool terminalCopy = automationCapture?.IsTerminal == true || _isTerminalSource(sourceWindow, sourceFocus);

        for (int attempt = 0; _isTriggerKeyPressed(_isPressed); attempt++)
        {
            if (!_isCurrentForeground(sourceWindow))
            {
                return _finish(_copySourceChanged(), LookupReason.SourceChanged);
            }
            if (attempt == 75)
            {
                return _finish(_copyKeysHeld(), LookupReason.TriggerKeysHeld);
            }
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }

        nint verifiedFocus = sourceFocus;
        bool retriedBeforeSend = false;
        if (await _prepareFocusAsync(requireFocusRecheck).ConfigureAwait(false) is { } prepared)
        {
            return prepared;
        }
        if (clipboardWindow == 0)
        {
            return _finish(new(CaptureStatus.Unavailable, Detail: "无法取得剪贴板，请稍后重试。"),
                LookupReason.ClipboardWindowMissing);
        }
        SelectionCapture result = await _withFreshSnapshotAsync(
            () => _takeSnapshotAsync(sourceWindow, clipboardWindow, cancellationToken),
            _tryCopyAsync, _freeBackup, cancellationToken).ConfigureAwait(false);
        return recorded ? result : _finish(result, LookupReason.ClipboardSnapshotRejected);

        // 用固定分支原因记录本次取词结果，正文只随结果返回给调用方。
        SelectionCapture _finish(SelectionCapture result, LookupReason reason)
        {
            recorded = true;
            LookupDiagnostics._record(reason, result.Status, sourceWindow, sourceFocus, startedAt, recovery.DismissCount,
                automationCapture);
            return terminalCopy ? result with { IsTerminal = true } : result;
        }

        // 保留最近一次 UIA 复查结果，并在识别到内嵌终端时锁定安全复制键。
        async Task<SelectionCapture> _recheckAsync(CancellationToken token)
        {
            SelectionCapture updated = await recheckFocus!(token).ConfigureAwait(false);
            automationCapture = updated;
            terminalCopy |= updated.IsTerminal;
            return updated;
        }

        // 检查复制焦点，记住所见的原生终端并阻止它进入功能区恢复。
        (nint Focus, bool Ribbon, SelectionCapture? Issue) _readPreparationState()
        {
            var (focus, ribbon, issue) = _readCopyPreparationState(sourceWindow, allowTerminal: true);
            terminalCopy |= _isTerminalSource(sourceWindow, focus);
            return (focus, ribbon, issue ?? (terminalCopy && ribbon ? _unverifiedFocus() : null));
        }

        // 选区复查期间遇到迟到的功能区时重新认领，复查直接取到选区时不打开剪贴板。
        async Task<SelectionCapture?> _prepareFocusAsync(bool requireRecheck)
        {
            var (focus, result, reason, probe) = await _prepareCopyFocusAsync(requireRecheck, sourceFocus, recovery, quickProbe,
                required => _stabilizeCopyFocusAsync(verifiedFocus, required, recovery,
                    _readPreparationState, _dismissRibbonAsync,
                    () => Stopwatch.GetElapsedTime(startedAt), () => Task.Delay(10, cancellationToken)),
                _readPreparationState,
                recheckFocus is null ? null : () => _recheckAsync(cancellationToken),
                () => !terminalCopy && _canProbeNoSelection(sourceWindow)).ConfigureAwait(false);
            if (result is not null)
            {
                return _finish(result, reason);
            }
            verifiedFocus = focus;
            terminalCopy |= automationCapture?.IsTerminal == true || _isTerminalSource(sourceWindow, verifiedFocus);
            quickProbe = probe;
            return null;
        }

        // 每次 Esc 之前复查 UIA 的密码框和终端状态，并保留剩余焦点预算。
        async Task<(bool Sent, SelectionCapture? Issue)> _dismissRibbonAsync(nint ribbonFocus, TimeSpan remaining)
        {
            if (terminalCopy || recheckFocus is null)
            {
                return (false, _unverifiedFocus());
            }
            if (remaining <= TimeSpan.Zero)
            {
                return (false, null);
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(remaining);
            try
            {
                SelectionCapture current = await _recheckAsync(deadline.Token).ConfigureAwait(false);
                if (_blockedInput(current) is { } blocked)
                {
                    return (false, blocked);
                }
                return (!deadline.IsCancellationRequested && _tryDismissRibbonKeyTips(sourceWindow, ribbonFocus), null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (false, null);
            }
        }

        // 快照与发键终检中尚未发键的迟到功能区只允许重新恢复一次。
        async Task<SelectionCapture?> _tryCopyAsync(List<(uint Format, nint Handle)> data, uint sequence)
        {
            bool requireRecheck = false;
            while (true)
            {
                if (await _prepareFocusAsync(requireRecheck).ConfigureAwait(false) is { } prepared)
                {
                    return prepared;
                }
                uint sourceProcess = _getProcess(sourceWindow);
                if (sourceProcess == 0)
                {
                    return _finish(_copySourceChanged(), LookupReason.SourceChanged);
                }
                uint focusProcess = _getFocusProcess(sourceWindow, verifiedFocus);
                cancellationToken.ThrowIfCancellationRequested();
                var (focus, ribbon, issue) = _readPreparationState();
                if (issue is not null)
                {
                    return _finish(issue, LookupReason.CopySendBlocked);
                }
                if (!ribbon)
                {
                    if (focus != verifiedFocus)
                    {
                        return _finish(_unverifiedFocus(), LookupReason.CopySendBlocked);
                    }
                    if (sequence != _sequence())
                    {
                        return null;
                    }
                    var (capture, reason) = await _copyAndRestoreAsync(sourceWindow, clipboardWindow, focus,
                        sourceProcess, focusProcess, sequence, data, quickProbe, terminalCopy).ConfigureAwait(false);
                    if (capture is not null)
                    {
                        return _finish(capture, reason);
                    }
                }
                if (retriedBeforeSend || recovery.DismissCount != 0)
                {
                    return _finish(_unverifiedFocus(), LookupReason.CopySendBlocked);
                }
                retriedBeforeSend = true;
                requireRecheck = true;
            }
        }
    }

    // 在最多两轮内稳定并复查复制焦点，拦截密码框和未经核验的焦点变化。
    internal static async Task<(nint Focus, SelectionCapture? Result, LookupReason Reason, bool QuickProbe)>
        _prepareCopyFocusAsync(bool requireRecheck, nint sourceFocus, CopyFocusRecovery recovery, bool quickProbe,
            Func<bool, Task<(nint Focus, bool Recheck, SelectionCapture? Issue, bool TimedOut)>> stabilize,
            Func<(nint Focus, bool Ribbon, SelectionCapture? Issue)> readState,
            Func<Task<SelectionCapture>>? recheckFocus, Func<bool> canProbeNoSelection)
    {
        for (int round = 0; round < 2; round++)
        {
            var (focus, recheck, issue, timedOut) = await stabilize(requireRecheck).ConfigureAwait(false);
            if (issue is not null)
            {
                return (0, issue, timedOut ? LookupReason.StabilizeTimeout : LookupReason.StabilizeBlocked, quickProbe);
            }
            if (!recheck)
            {
                return (focus, null, default, quickProbe);
            }
            if (recheckFocus is null)
            {
                return (0, _unverifiedFocus(), LookupReason.RecheckBlocked, quickProbe);
            }

            SelectionCapture updated = await recheckFocus().ConfigureAwait(false);
            if (updated.Status == CaptureStatus.Protected)
            {
                return (0, updated, LookupReason.RecheckBlocked, quickProbe);
            }
            var (currentFocus, ribbon, currentIssue) = readState();
            if (currentIssue is not null)
            {
                return (0, currentIssue, LookupReason.RecheckBlocked, quickProbe);
            }
            if (round == 0 && ribbon && recovery.DismissCount < MaxRibbonDismissAttempts)
            {
                requireRecheck = true;
                continue;
            }
            if (ribbon || currentFocus != focus)
            {
                return (0, _unverifiedFocus(), LookupReason.RecheckMismatch, quickProbe);
            }
            if (round == 0 && recovery.DismissCount > 0 && !recovery.RetriedUia && updated.FocusMovedWithinWindow)
            {
                recovery.RetriedUia = true;
                requireRecheck = true;
                continue;
            }

            bool originalFocusRetained = sourceFocus != 0 && focus == sourceFocus && recovery.DismissCount == 0;
            SelectionCapture? result = _afterFocusRecheck(updated, canProbeNoSelection, out quickProbe, originalFocusRetained);
            if (result?.Status == CaptureStatus.Selected)
            {
                return (focus, result with { VerifiedFocus = focus }, LookupReason.AfterRecheckSelected, quickProbe);
            }
            LookupReason reason = result?.Status == CaptureStatus.Unavailable
                ? LookupReason.AfterRecheckUnverified : LookupReason.AfterRecheckResult;
            return (focus, result, reason, quickProbe);
        }
        return (0, _unverifiedFocus(), LookupReason.RecheckMismatch, quickProbe);
    }

    // 普通焦点立即返回，恢复期两次 Esc 至少相隔 120 毫秒，编辑焦点需连续稳定 30 毫秒。
    internal static async Task<(nint Focus, bool Recheck, SelectionCapture? Issue, bool TimedOut)>
        _stabilizeCopyFocusAsync(nint originalFocus, bool requireRecheck, CopyFocusRecovery recovery,
            Func<(nint Focus, bool Ribbon, SelectionCapture? Issue)> readState,
            Func<nint, TimeSpan, Task<(bool Sent, SelectionCapture? Issue)>> dismissRibbon,
            Func<TimeSpan> elapsed, Func<Task> wait)
    {
        TimeSpan deadline = elapsed() + CopyFocusBudget;
        nint? stableFocus = null;
        TimeSpan stableSince = TimeSpan.Zero;
        while (elapsed() < deadline)
        {
            var (focus, ribbon, issue) = readState();
            if (issue is not null)
            {
                return (0, false, issue, false);
            }
            if (!requireRecheck && !ribbon && focus == originalFocus && (recovery.DismissCount == 0 || focus != 0))
            {
                return (focus, false, null, false);
            }
            requireRecheck = true;

            if (ribbon)
            {
                stableFocus = null;
                if (recovery.DismissCount < MaxRibbonDismissAttempts
                    && (recovery.DismissCount == 0 || elapsed() - recovery.LastDismissedAt >= RibbonDismissInterval))
                {
                    var (sent, dismissIssue) = await dismissRibbon(focus, deadline - elapsed()).ConfigureAwait(false);
                    if (dismissIssue is not null)
                    {
                        return (0, false, dismissIssue, false);
                    }
                    if (sent)
                    {
                        recovery.DismissCount++;
                        recovery.LastDismissedAt = elapsed();
                    }
                }
            }
            else if (recovery.DismissCount > 0 && focus == 0)
            {
                stableFocus = null;
            }
            else if (stableFocus != focus)
            {
                stableFocus = focus;
                stableSince = elapsed();
            }
            else if (elapsed() - stableSince >= CopyFocusStability)
            {
                return (focus, true, null, false);
            }

            await wait().ConfigureAwait(false);
        }
        return (0, false, _unverifiedFocus(), true);
    }

    // 在整笔取词中共享 Esc 次数、最后发送时刻和额外 UIA 复查状态。
    internal sealed class CopyFocusRecovery
    {
        internal int DismissCount;
        internal TimeSpan LastDismissedAt;
        internal bool RetriedUia;
    }

    // 旧备份先释放，最多等待并重取一次。发键后的任何结果都不再重试。
    internal static async Task<SelectionCapture> _withFreshSnapshotAsync(
        Func<Task<(List<(uint Format, nint Handle)>? Data, uint Sequence, SelectionCapture? Error)>> takeSnapshot,
        Func<List<(uint Format, nint Handle)>, uint, Task<SelectionCapture?>> tryCopy,
        Action<List<(uint Format, nint Handle)>> freeBackup, CancellationToken token)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var (data, sequence, error) = await takeSnapshot().ConfigureAwait(false);
            if (data is null)
            {
                return error!;
            }

            try
            {
                if (sequence == 0)
                {
                    return new(CaptureStatus.Unavailable, Detail: "Windows 未提供当前剪贴板的序列号。");
                }
                if (await tryCopy(data, sequence).ConfigureAwait(false) is { } result)
                {
                    return result;
                }
            }
            finally
            {
                freeBackup(data);
            }

            if (attempt == 0)
            {
                await Task.Delay(28, token).ConfigureAwait(false);
            }
        }
        return new(CaptureStatus.Unavailable, Detail: "剪贴板在取词前发生变化，请重试。");
    }

    // 在同一线程备份并关闭剪贴板，备份时允许同源功能区由发键前的复查处理。
    private static async Task<(List<(uint Format, nint Handle)>? Data, uint Sequence, SelectionCapture? Error)>
        _takeSnapshotAsync(nint sourceWindow, nint clipboardWindow, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (_readCopyFocus(sourceWindow, out _, out _, allowTerminal: true) is { } issue)
            {
                return (null, 0, issue);
            }
            if (_openClipboard(clipboardWindow))
            {
                break;
            }
            if (attempt == 2)
            {
                return (null, 0, new(CaptureStatus.Unavailable, Detail: "剪贴板正被占用，请稍后重试。"));
            }
            await Task.Delay(15, token).ConfigureAwait(false);
        }

        try
        {
            var data = _snapshot(out string? error, out _, token);
            uint sequence = _sequence();
            if (data is not null)
            {
                return (data, sequence, null);
            }
            var status = sequence == 0 ? CaptureStatus.Unavailable : CaptureStatus.NeedsManualCopy;
            return (null, sequence, new(status, Detail: error) { ClipboardSequence = sequence });
        }
        finally
        {
            _closeClipboard();
        }
    }

    // 原生焦点稳定后，明确的 UIA 焦点变动仍阻断，原控件保持不变时可容忍接口不可用。
    internal static SelectionCapture? _afterFocusRecheck(SelectionCapture capture, Func<bool> canProbeNoSelection,
        out bool quickProbe, bool originalFocusRetained = false)
    {
        quickProbe = false;
        if (capture.Status == CaptureStatus.Protected)
        {
            return capture;
        }
        if (capture.FocusMovedWithinWindow)
        {
            return _unverifiedFocus();
        }
        quickProbe = capture.Status == CaptureStatus.NoSelection && !capture.IsTerminal && canProbeNoSelection();
        if (quickProbe || capture.FallbackMode == ClipboardFallbackMode.Automatic)
        {
            return capture.AutomationFocusChecked || (originalFocusRetained && capture.Status == CaptureStatus.Unavailable)
                ? null : _unverifiedFocus();
        }
        return capture;
    }

    // 复制和读回只接受原窗口的实际编辑焦点，功能区和浮动弹窗不参与。
    private static SelectionCapture? _checkCopySource(nint source, out nint focus, bool allowTerminal = false)
    {
        SelectionCapture? issue = _readCopyFocus(source, out focus, out bool ribbon, allowTerminal);
        return issue ?? (ribbon ? _unverifiedFocus() : null);
    }

    // 轮询前复核顶层窗口与按键，先处理安全问题再交给焦点等待逻辑。
    private static (nint Focus, bool Ribbon, SelectionCapture? Issue) _readCopyPreparationState(nint source,
        bool allowTerminal = false)
    {
        if (!_isCurrentForeground(source))
        {
            return (0, false, _copySourceChanged());
        }
        if (_isTriggerKeyPressed(_isPressed))
        {
            return (0, false, _copyKeysHeld());
        }
        SelectionCapture? issue = _readCopyFocus(source, out nint focus, out bool ribbon, allowTerminal);
        return (focus, ribbon, issue);
    }

    // 读取原生焦点与保护状态，只有同源的功能区弹窗可以进入恢复流程。
    private static SelectionCapture? _readCopyFocus(nint source, out nint focus, out bool ribbon, bool allowTerminal = false)
    {
        focus = 0;
        ribbon = false;
        if (!_isCurrentForeground(source))
        {
            return _copySourceChanged();
        }
        if (!WindowsHotkey._tryGetFocusState(source, out focus, out bool inMenu))
        {
            return _unverifiedFocus();
        }
        if (SelectionReader._isNativePassword(focus))
        {
            return new(CaptureStatus.Protected, Detail: "此控件包含受保护文本。");
        }
        if (!allowTerminal && _isTerminalSource(source, focus))
        {
            return SelectionReader._terminalNeedsSelection();
        }
        if (inMenu)
        {
            return new(CaptureStatus.Unavailable, Detail: "来源窗口正在使用菜单，请返回选区后重试。");
        }
        if (SelectionReader._isRibbonWindowClass(SelectionReader._getWindowClass(source)))
        {
            return _unverifiedFocus();
        }
        ribbon = _isRibbonFocusInSource(source, focus);
        return focus == 0 || _isFocusInSource(source, focus) || ribbon ? null : _unverifiedFocus();
    }

    // 在当前的同源功能区焦点上发 Esc，注入前最后复核焦点、菜单和所有触发键。
    private static bool _tryDismissRibbonKeyTips(nint source, nint expectedFocus)
    {
        if (_readCopyFocus(source, out nint focus, out bool ribbon) is not null || !ribbon || focus != expectedFocus)
        {
            return false;
        }
        return _sendKeyTap(EscapeKey, () =>
            WindowsHotkey._tryGetFocusState(source, out nint latest, out bool inMenu) && !inMenu
            && latest == expectedFocus && _isRibbonFocusInSource(source, latest) && _isCurrentForeground(source)
            && !_isTerminalSource(source, latest) && !SelectionReader._isNativePassword(latest)
            && !_isTriggerKeyPressed(_isPressed));
    }

    // 在复查发现密码框或终端时返回对应的输入拦截结果。
    private static SelectionCapture? _blockedInput(SelectionCapture capture) =>
        capture.Status == CaptureStatus.Protected ? capture
            : capture.IsTerminal ? SelectionReader._terminalNeedsSelection() : null;

    // 检查发起本次取词的顶层窗口是否仍在前台。
    private static bool _isCurrentForeground(nint source) => SelectionReader._isCurrentSource(source, 0);

    // 生成来源顶层窗口切换的提示。
    private static SelectionCapture _copySourceChanged() => new(CaptureStatus.Unavailable, Detail: "来源窗口已切换。");

    // 生成取词快捷键尚未松开的提示。
    private static SelectionCapture _copyKeysHeld() => new(CaptureStatus.Unavailable, Detail: "请松开快捷键后重新取词。");

    // 只有同一顶层窗口内的非空焦点才有资格替代原焦点。
    internal static bool _isFocusInSource(nint source, nint focus) =>
        source != 0 && focus != 0 && _getAncestor(focus, RootWindow) == source;

    // 只有同一窗口树或同进程同根宿主的 Office 工具栏才可进入恢复流程。
    internal static bool _isRibbonFocusInSource(nint source, nint focus)
    {
        if (source == 0 || focus == 0 || !SelectionReader._isRibbonWindowClass(SelectionReader._getWindowClass(focus)))
        {
            return false;
        }
        if (_isFocusInSource(source, focus))
        {
            return true;
        }
        uint focusProcess = _getProcess(focus);
        return focusProcess != 0 && focusProcess == _getProcess(source) && _getAncestor(focus, RootOwnerWindow) == source;
    }

    // 焦点改变后无法确认安全性，不向该控件发键。
    internal static SelectionCapture _unverifiedFocus() =>
        new(CaptureStatus.Unavailable, Detail: "来源窗口内的输入焦点已切换，请重新选中文字后重试。");

    // 只有发键终检遇到同源功能区时返回空结果，任何已尝试注入的组合键都不会重试。
    private static async Task<(SelectionCapture? Capture, LookupReason Reason)> _copyAndRestoreAsync(nint sourceWindow, nint clipboardWindow,
        nint sourceFocus, uint sourceProcess, uint focusProcess, uint previousSequence,
        List<(uint Format, nint Handle)> previousData, bool quickProbe, bool terminalCopy = false)
    {
        SelectionCapture? sendIssue = null;
        bool ribbonBeforeSend = false;
        ushort chordKey = terminalCopy ? InsertKey : CopyKey;
        long sentAt = Stopwatch.GetTimestamp();
        (bool pressed, bool released) = await _sendControlChordAsync(chordKey, _canSendCopy).ConfigureAwait(false);
        if (!pressed)
        {
            if (ribbonBeforeSend)
            {
                return (null, LookupReason.CopySendBlocked);
            }
            return sendIssue is not null
                ? (sendIssue, LookupReason.CopySendBlocked)
                : (new(CaptureStatus.Unavailable, Detail: "来源应用未接受复制。"), LookupReason.CopySendRejected);
        }

        TimeSpan receiveBudget = _receiveBudget(quickProbe || terminalCopy, previousData.Count > 0);
        do
        {
            if (!SelectionReader._isCurrentSource(sourceWindow, 0))
            {
                return (_copySourceChanged(), LookupReason.SourceChanged);
            }
            uint observedSequence = _sequence();
            if (observedSequence != 0 && observedSequence != previousSequence && _openClipboard(clipboardWindow))
            {
                try
                {
                    SelectionCapture capture = _readAndRestore(previousSequence, observedSequence, previousData,
                        sourceWindow, sourceFocus, sourceProcess, focusProcess, sentAt, released, terminalCopy);
                    if (terminalCopy)
                    {
                        capture = capture with { IsTerminal = true };
                    }
                    LookupReason reason = capture.Status switch
                    {
                        CaptureStatus.Copied => terminalCopy ? LookupReason.TerminalCopyOk : LookupReason.CopyOk,
                        CaptureStatus.NeedsManualCopy when terminalCopy => LookupReason.TerminalNeedsManualCopy,
                        CaptureStatus.NoSelection => LookupReason.CopyNoSelection,
                        _ => LookupReason.CopyReadRejected,
                    };
                    return (capture, reason);
                }
                finally
                {
                    _closeClipboard();
                }
            }
            await Task.Delay(Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds < 40 ? 3 : 15).ConfigureAwait(false);
        } while (Stopwatch.GetElapsedTime(sentAt) < receiveBudget);
        if (terminalCopy)
        {
            return (new SelectionCapture(CaptureStatus.NeedsManualCopy, Detail: "未检测到终端新复制的选区。")
                { ClipboardSequence = previousSequence, IsTerminal = true }, LookupReason.TerminalNeedsManualCopy);
        }
        return (new(CaptureStatus.NoSelection, Detail: "来源应用没有返回新的剪贴板文字。"), LookupReason.CopyNoSelection);

        // 在实际注入前拒绝功能区和移位焦点，仅同源功能区可报告尚未发键的恢复机会。
        bool _canSendCopy()
        {
            var (focus, ribbon, issue) = _readCopyPreparationState(sourceWindow, allowTerminal: true);
            sendIssue = issue;
            if (sendIssue is not null)
            {
                return false;
            }
            if ((!terminalCopy && _isTerminalSource(sourceWindow, focus)) || (terminalCopy && ribbon))
            {
                sendIssue = _unverifiedFocus();
            }
            else if (!_isCurrentForeground(sourceWindow))
            {
                sendIssue = _copySourceChanged();
            }
            else if (!WindowsHotkey._tryGetFocusState(sourceWindow, out nint latest, out bool inMenu)
                || latest != focus || inMenu || SelectionReader._isNativePassword(latest))
            {
                sendIssue = _unverifiedFocus();
            }
            else if (_isTriggerKeyPressed(_isPressed))
            {
                sendIssue = _copyKeysHeld();
            }
            else if (ribbon)
            {
                ribbonBeforeSend = true;
                return false;
            }
            else if (focus != sourceFocus)
            {
                sendIssue = _unverifiedFocus();
            }
            return sendIssue is null;
        }
    }

    // UIA 空选区的探测短等一次，常规回退根据是否有备份为慢应用留出时间。
    internal static TimeSpan _receiveBudget(bool quickProbe, bool hasBackup) =>
        TimeSpan.FromMilliseconds(quickProbe ? 350 : hasBackup ? 1200 : 650);

    // 在 Ctrl 组合键按下前复核目标，抬起事件始终发送以避免修饰键卡住。
    private static Task<(bool Pressed, bool Released)> _sendControlChordAsync(ushort key, Func<bool> canSend)
    {
        Input[] down = [_key(Control, 0), _key(key, 0)];
        Input[] up = [_key(key, KeyUp), _key(Control, KeyUp)];
        int inputSize = Marshal.SizeOf<Input>();
        return _sendChordAsync(keyUp => keyUp || canSend() ? _sendInput(2, keyUp ? up : down, inputSize) : 0,
            () => Task.Delay(15));
    }

    // 保留复制流程的组合键测试入口。
    internal static Task<(bool Pressed, bool Released)> _sendCopyChordAsync(Func<bool, uint> sendKeys, Func<Task> hold) =>
        _sendChordAsync(sendKeys, hold);

    // 分两拍注入组合键，等待失败或只按下一部分时也释放，释放不完整时补发。
    internal static async Task<(bool Pressed, bool Released)> _sendChordAsync(Func<bool, uint> sendKeys, Func<Task> hold)
    {
        uint pressed = 0;
        uint released = 0;
        try
        {
            pressed = sendKeys(false);
            if (pressed == 2)
            {
                await hold().ConfigureAwait(false);
            }
        }
        finally
        {
            if (pressed != 0)
            {
                released = sendKeys(true);
                if (released != 2)
                {
                    released = sendKeys(true);
                }
            }
        }
        return (pressed == 2, released == 2);
    }

    // 只读本次由原窗口或其内容进程手动复制的新文字，不改写剪贴板。
    internal static SelectionCapture _readManualCopy(nint sourceWindow, nint clipboardWindow, uint previousSequence,
        nint sourceFocus = 0)
    {
        if (!SelectionReader._isCurrentSource(sourceWindow, sourceFocus, strictFocus: true))
        {
            return new(CaptureStatus.Unavailable, Detail: "来源窗口或输入焦点已切换。");
        }
        bool isTerminal = _isTerminalSource(sourceWindow, sourceFocus);
        if (clipboardWindow == 0 || !_openClipboard(clipboardWindow))
        {
            return new(CaptureStatus.NeedsManualCopy, Detail: "剪贴板正被占用。")
            {
                ClipboardSequence = previousSequence,
                IsTerminal = isTerminal,
            };
        }

        try
        {
            SelectionCapture capture = _readFreshText(previousSequence, sourceWindow, _getProcess(sourceWindow),
                _getFocusProcess(sourceWindow, sourceFocus));
            if (!SelectionReader._isCurrentSource(sourceWindow, sourceFocus, strictFocus: true))
            {
                return new(CaptureStatus.Unavailable, Detail: "读取时来源窗口已切换。");
            }
            return capture.Status switch
            {
                CaptureStatus.Copied => capture with { VerifiedFocus = sourceFocus, IsTerminal = isTerminal },
                CaptureStatus.NeedsManualCopy => capture with { IsTerminal = isTerminal },
                _ => capture,
            };
        }
        finally
        {
            _closeClipboard();
        }
    }

    // 在剪贴板锁内排除旧数据和其他应用的复制，再读取新文本。
    private static SelectionCapture _readFreshText(uint previousSequence, nint sourceWindow, uint sourceProcess, uint focusProcess)
    {
        uint currentSequence = _sequence();
        if (currentSequence == 0)
        {
            return new(CaptureStatus.Unavailable, Detail: "Windows 未提供当前剪贴板的序列号。");
        }
        if (currentSequence == previousSequence)
        {
            return new(CaptureStatus.NeedsManualCopy) { ClipboardSequence = previousSequence };
        }

        if (!_isSourceCopy(previousSequence, currentSequence, _clipboardOwner(), sourceWindow, sourceProcess, focusProcess))
        {
            return new(CaptureStatus.NeedsManualCopy, Detail: "剪贴板内容来自其他应用。")
            {
                ClipboardSequence = currentSequence,
            };
        }

        SelectionCapture capture = _readUnicodeText("");
        return capture.Status == CaptureStatus.Copied
            ? capture
            : new(CaptureStatus.NeedsManualCopy, Detail: capture.Detail) { ClipboardSequence = _sequence() };
    }

    // 在一次剪贴板锁内读取并恢复，所有者明确时允许来源窗口内的焦点迁移。
    private static SelectionCapture _readAndRestore(uint previousSequence, uint observedSequence,
        List<(uint Format, nint Handle)> previousData, nint sourceWindow, nint sourceFocus,
        uint sourceProcess, uint focusProcess, long sentAt, bool fullShortcutSent, bool terminalCopy)
    {
        if (_checkCopySource(sourceWindow, out nint postCopyFocus, allowTerminal: true) is { } issue)
        {
            return issue;
        }

        nint clipboardOwner = _clipboardOwner();
        uint currentSequence = _sequence();
        bool promptUnownedCopy = clipboardOwner == 0 && fullShortcutSent
            && _isPromptUnownedCopy(previousSequence, observedSequence, currentSequence, sourceFocus, postCopyFocus,
                Stopwatch.GetElapsedTime(sentAt)) && _isClipboardFormatAvailable(UnicodeText);
        if (!promptUnownedCopy
            && !_isSourceCopy(previousSequence, currentSequence, clipboardOwner, sourceWindow, sourceProcess, focusProcess))
        {
            return new(CaptureStatus.Unavailable, Detail: "无法确认剪贴板内容来自本次复制。");
        }
        if (!_isSafeCopyResult(out _, out SelectionCapture? readIssue))
        {
            return readIssue!;
        }

        SelectionCapture captured;
        bool restored = false;
        SelectionCapture? restoreIssue = null;
        try
        {
            if (terminalCopy)
            {
                // 内嵌终端可能由编辑器进程写入剪贴板，单行加换行仍是有效选区。
                captured = _readUnicodeText("");
            }
            else
            {
                uint clipboardProcess = _getProcess(clipboardOwner);
                string name = _processName(sourceProcess);
                if (!_isLineCopyEditor(name) && clipboardProcess != 0 && clipboardProcess != sourceProcess)
                {
                    name = _processName(clipboardProcess);
                }
                captured = _readUnicodeText(name);
            }
        }
        finally
        {
            if (_isSafeCopyResult(out postCopyFocus, out restoreIssue))
            {
                restored = _restore(previousData);
            }
        }

        if (restoreIssue is not null)
        {
            return restoreIssue;
        }
        if (!SelectionReader._isCurrentSource(sourceWindow, 0))
        {
            return new(CaptureStatus.Unavailable, Detail: "来源窗口已切换。");
        }
        if (!restored)
        {
            return new(CaptureStatus.Unavailable, Detail: "Windows 未能还原已备份的剪贴板格式。");
        }
        return captured.Status == CaptureStatus.NeedsManualCopy
            ? captured with { ClipboardSequence = _sequence() }
            : captured with { VerifiedFocus = postCopyFocus };

        // 无所有者的复制还要求原生焦点与发键时一致，包括前后都没有子句柄。
        bool _isSafeCopyResult(out nint focus, out SelectionCapture? failure)
        {
            failure = _checkCopySource(sourceWindow, out focus, allowTerminal: true);
            if (failure is not null)
            {
                return false;
            }
            if (!SelectionReader._isCurrentSource(sourceWindow, 0))
            {
                failure = new(CaptureStatus.Unavailable, Detail: "来源窗口已切换。");
            }
            else if (promptUnownedCopy && focus != sourceFocus)
            {
                failure = _unverifiedFocus();
            }
            return failure is null;
        }
    }

    // 在剪贴板锁内核对新序列号，并按窗口树或来源进程确认所有者。
    private static bool _isSourceCopy(uint previousSequence, uint currentSequence, nint owner,
        nint sourceWindow, uint sourceProcess, uint focusProcess)
    {
        if (currentSequence == 0 || currentSequence == previousSequence || owner == 0)
        {
            return false;
        }
        if (owner == sourceWindow || _getAncestor(owner, RootWindow) == sourceWindow)
        {
            return true;
        }

        uint ownerProcess = _getProcess(owner);
        if (ownerProcess == 0)
        {
            return false;
        }
        if (ownerProcess == sourceProcess || ownerProcess == focusProcess)
        {
            return true;
        }

        bool matched = false;
        _enumChildWindows(sourceWindow, (child, _) =>
        {
            matched = _isWindowVisible(child) && _getProcess(child) == ownerProcess;
            return !matched;
        }, 0);
        return matched;
    }

    // 无所有者时要求发键前后焦点一致，新序列在取锁前后不变，并限制发键后的时间。
    internal static bool _isPromptUnownedCopy(uint previousSequence, uint observedSequence, uint currentSequence,
        nint sourceFocus, nint postCopyFocus, TimeSpan elapsed) =>
        sourceFocus == postCopyFocus && currentSequence != 0 && currentSequence != previousSequence
        && currentSequence == observedSequence && elapsed <= UnownedCopyWindow;

    // 只有同一窗口树下的原生焦点进程可以证明来源。
    private static uint _getFocusProcess(nint sourceWindow, nint focus) =>
        _isFocusInSource(sourceWindow, focus) ? _getProcess(focus) : 0;

    // 识别独立终端和原生控制台，焦点与前台窗口来自不同进程时也核对焦点。
    internal static bool _isTerminalSource(nint sourceWindow, nint sourceFocus) =>
        _isTerminalWindow(sourceWindow) || (sourceFocus != 0 && sourceFocus != sourceWindow && _isTerminalWindow(sourceFocus));

    // 先检查原生终端类，再按拥有窗口的可执行程序名识别终端。
    private static bool _isTerminalWindow(nint window) =>
        _isTerminalWindowClass(SelectionReader._getWindowClass(window)) || _isTerminalProcess(_processName(_getProcess(window)));

    // 按原生宿主类名识别 Windows 控制台及已知的第三方终端。
    internal static bool _isTerminalWindowClass(string name) =>
        name.Equals("ConsoleWindowClass", StringComparison.OrdinalIgnoreCase)
        || name.Equals("CASCADIA_HOSTING_WINDOW_CLASS", StringComparison.OrdinalIgnoreCase)
        || name.Equals("PuTTY", StringComparison.OrdinalIgnoreCase)
        || name.Equals("mintty", StringComparison.OrdinalIgnoreCase)
        || name.Equals("VirtualConsoleClass", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Xshell", StringComparison.OrdinalIgnoreCase);

    // 用进程名识别已知终端，包含可执行文件名带版本号的便携版。
    internal static bool _isTerminalProcess(string name) =>
        TerminalProcesses.Contains(name)
        || name.StartsWith("Xshell", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("MobaXterm", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("SecureCRT", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("putty", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("kitty", StringComparison.OrdinalIgnoreCase);

    // 识别不了整行标记的编辑器，优先信任 UIA 已经判断出的空选区。
    internal static bool _canProbeNoSelection(string name) =>
        !_isTerminalProcess(name) && (!_isLineCopyEditor(name) || _hasEditorCopyMarker(name));

    // 只有已知的 VS Code 系应用使用编号开头的终端输入框标签。
    internal static bool _isVsCodeEditor(nint window) => VsCodeEditors.Contains(_processName(_getProcess(window)));

    // 按前台窗口的进程名决定是否进行空选区探测。
    internal static bool _canProbeNoSelection(nint window) =>
        _canProbeNoSelection(_processName(_getProcess(window)));

    // 窗口不存在或没有所有者时返回 0。
    private static uint _getProcess(nint window)
    {
        WindowsHotkey._getWindowThreadProcessId(window, out uint processId);
        return processId;
    }

    // 先枚举当前格式，再读取数据，避免延迟渲染增补格式时影响枚举。
    private static List<(uint Format, nint Handle)>? _snapshot(out string? failure, out bool hadFormats,
        CancellationToken token)
    {
        var formats = new List<(uint Format, string Label)>();
        hadFormats = false;
        uint format = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Marshal.SetLastPInvokeError(0);
            format = _nextFormat(format);
            if (format == 0)
            {
                if (Marshal.GetLastPInvokeError() != 0)
                {
                    failure = "Windows 未能列出剪贴板格式。";
                    return null;
                }
                break;
            }

            hadFormats = true;
            string label = _formatLabel(format);
            if (_isSnapshotFormat(format, label))
            {
                formats.Add((format, label));
            }
        }

        return _backupClipboardFormats(formats, token, _getClipboardData,
            _dataSize, _duplicateData, _freeBackup, out failure);
    }

    // 普通格式失败时继续备份，隐私标记无法备份或数据超出上限时中止。
    internal static List<(uint Format, nint Handle)>? _backupClipboardFormats(List<(uint Format, string Label)> formats,
        CancellationToken token, Func<uint, nint> getData,
        Func<uint, nint, nuint> dataSize, Func<uint, nint, nuint, nint> duplicateData,
        Action<List<(uint Format, nint Handle)>> freeBackup, out string? failure)
    {
        var snapshot = new List<(uint Format, nint Handle)>();
        failure = "未能备份原剪贴板。";
        nuint totalSize = 0;
        try
        {
            _prioritizeBitmapFormats(formats);
            bool bitmapBackedUp = false;
            foreach (var (format, label) in formats)
            {
                token.ThrowIfCancellationRequested();
                if (bitmapBackedUp && _isBitmapFamily(format))
                {
                    continue;
                }

                nint handle = getData(format);
                token.ThrowIfCancellationRequested();
                nuint size = dataSize(format, handle);
                if (size > MaxClipboardBytes - totalSize)
                {
                    failure = "原剪贴板的数据超出 128 MiB 备份上限。";
                    return null;
                }

                nint duplicate = duplicateData(format, handle, size);
                if (duplicate != 0)
                {
                    snapshot.Add((format, duplicate));
                    totalSize += size;
                    bitmapBackedUp |= _isBitmapFamily(format);
                }
                else if (PrivacyFormats.Contains(label))
                {
                    failure = "未能备份原剪贴板的隐私标记。";
                    return null;
                }
            }
            failure = null;
            return snapshot;
        }
        finally
        {
            if (failure is not null)
            {
                freeBackup(snapshot);
            }
        }
    }

    // 在第一个位图的位置优先尝试 DIBV5、DIB、位图，保持 PNG 等独立格式的原有顺序。
    internal static void _prioritizeBitmapFormats(List<(uint Format, string Label)> formats)
    {
        int first = formats.FindIndex(entry => _isBitmapFamily(entry.Format));
        if (first < 0)
        {
            return;
        }
        var bitmaps = formats.Where(entry => _isBitmapFamily(entry.Format))
            .OrderByDescending(entry => entry.Format).ToArray();
        formats.RemoveAll(entry => _isBitmapFamily(entry.Format));
        formats.InsertRange(first, bitmaps);
    }

    // Windows 可以按需在这三种位图表示之间转换。
    internal static bool _isBitmapFamily(uint format) => format is BitmapFormat or DibFormat or DibV5Format;

    // 仅备份已知有独立复制契约的格式，跳过 OLE 传输数据以及其他未识别的注册格式。
    internal static bool _isSnapshotFormat(uint format, string label) =>
        format is 1 or BitmapFormat or 4 or 5 or 6 or 7 or DibFormat or 10 or 11 or 12 or UnicodeText or 15 or 16 or DibV5Format
        || (format is >= 0xC000 and <= 0xFFFF && (SnapshotFormats.Contains(label) || PrivacyFormats.Contains(label)));

    // 位图是 GDI 句柄，按图像行大小估算占用。其他可支持格式使用全局内存。
    private static nuint _dataSize(uint format, nint handle)
    {
        if (format != BitmapFormat)
        {
            return handle == 0 ? 0 : _globalSize(handle);
        }
        if (_getBitmapInfo(handle, Marshal.SizeOf<BitmapInfo>(), out var bitmap) == 0
            || bitmap.WidthBytes <= 0 || bitmap.Height <= 0 || bitmap.Planes == 0)
        {
            return 0;
        }
        long bytes = (long)bitmap.WidthBytes * bitmap.Height;
        return bytes > MaxClipboardBytes / bitmap.Planes
            ? MaxClipboardBytes + 1
            : (nuint)(bytes * bitmap.Planes);
    }

    // 按实际格式复制句柄，已注册的零字节设置也保留原格式编号。
    private static nint _duplicateData(uint format, nint handle, nuint size)
    {
        if (handle == 0)
        {
            return 0;
        }
        if (size == 0)
        {
            return format >= 0xC000 && _globalFlags(handle) != 0x8000 ? _globalAlloc(2, 0) : 0;
        }
        nint duplicate = _oleDuplicateData(handle, (ushort)format, 2);
        return duplicate != handle ? duplicate : 0;
    }

    // 展示可识别的注册格式名称，内置格式使用固定编号。
    private static string _formatLabel(uint format)
    {
        if (format < 0xC000)
        {
            return $"Windows 格式 {format}";
        }
        var name = new StringBuilder(256);
        return _formatName(format, name, name.Capacity) != 0 ? name.ToString() : "";
    }

    // 在调用者已经打开剪贴板时，只读取本次可查词的字符数。
    private static SelectionCapture _readUnicodeText(string sourceName)
    {
        EditorCopySelection selection = _readEditorCopySelection(sourceName);
        if (selection == EditorCopySelection.Empty)
        {
            return new(CaptureStatus.NoSelection);
        }

        nint handle = _getClipboardData(UnicodeText);
        nuint characters = handle == 0 ? 0 : _globalSize(handle) / sizeof(char);
        int count = (int)Math.Min(characters, (nuint)SelectionReader.MaxTextLength + 1);
        nint source = count == 0 ? 0 : _globalLock(handle);
        if (source == 0)
        {
            return new(CaptureStatus.NoSelection, Detail: "剪贴板没有可读取的文本。");
        }
        try
        {
            string text = Marshal.PtrToStringUni(source, count).Split('\0', 2)[0];
            return _classifyCopiedText(text, () => _isLineCopyEditor(sourceName), selection);
        }
        finally
        {
            _globalUnlock(handle);
        }

    }

    // 先信任明确的编辑器标记，缺少标记时仅对已知编辑器使用单行行尾规则。
    internal static SelectionCapture _classifyCopiedText(string text, Func<bool> fromLineCopyEditor,
        EditorCopySelection selection = EditorCopySelection.Unknown)
    {
        if (selection == EditorCopySelection.Empty)
        {
            return new(CaptureStatus.NoSelection);
        }
        if (text.Length > SelectionReader.MaxTextLength)
        {
            return new(CaptureStatus.TooLong, Detail: "一次最多处理 1000 个字符。");
        }
        if (selection == EditorCopySelection.Ambiguous)
        {
            return new(CaptureStatus.NeedsManualCopy, Detail: "多光标复制可能包含未选中的整行。");
        }
        ReadOnlySpan<char> withoutLineEnding = text.AsSpan().TrimEnd("\r\n");
        if (selection == EditorCopySelection.Unknown && withoutLineEnding.Length < text.Length
            && !withoutLineEnding.ContainsAny('\r', '\n') && fromLineCopyEditor())
        {
            return new(CaptureStatus.NeedsManualCopy, Detail: "无法区分编辑器选区和自动复制的整行。");
        }
        text = text.Trim();
        return text.Length == 0 ? new(CaptureStatus.NoSelection) : new(CaptureStatus.Copied, text);
    }

    // 仅在已核验的编辑器复制中读取对应的注册标记，调用方持有剪贴板锁。
    private static EditorCopySelection _readEditorCopySelection(string name)
    {
        if (name.Equals("devenv", StringComparison.OrdinalIgnoreCase))
        {
            uint lineTag = _registerClipboardFormat(VisualStudioLineTag);
            return _visualStudioCopySelection(lineTag != 0, lineTag != 0 && _isClipboardFormatAvailable(lineTag));
        }
        if (!VsCodeEditors.Contains(name))
        {
            return EditorCopySelection.Unknown;
        }

        uint format = _registerClipboardFormat(ChromiumWebCustomData);
        if (format == 0 || !_isClipboardFormatAvailable(format))
        {
            return EditorCopySelection.Unknown;
        }
        nint handle = _getClipboardData(format);
        nuint size = handle == 0 ? 0 : _globalSize(handle);
        nint data = size >= 8 ? _globalLock(handle) : 0;
        if (data == 0)
        {
            return EditorCopySelection.Unknown;
        }
        try
        {
            int payloadLength = Marshal.ReadInt32(data);
            if (payloadLength < 4 || payloadLength > MaxEditorMetadataBytes || (nuint)(4 + payloadLength) > size)
            {
                return EditorCopySelection.Unknown;
            }
            // GlobalSize 可能包含分配器尾部填充，只复制 Pickle 头和声明的负载。
            byte[] pickle = new byte[4 + payloadLength];
            Marshal.Copy(data, pickle, 0, pickle.Length);
            return _readCodeClipboardSelection(pickle);
        }
        finally
        {
            _globalUnlock(handle);
        }
    }

    // Visual Studio 的整行复制标记只需检查存在性，注册失败时按未知数据处理。
    internal static EditorCopySelection _visualStudioCopySelection(bool formatRegistered, bool lineTagPresent) =>
        !formatRegistered ? EditorCopySelection.Unknown : lineTagPresent ? EditorCopySelection.Empty : EditorCopySelection.Confirmed;

    // 读取 Chromium Windows Pickle 中的版本 1 编辑器元数据，损坏、缺失或未知版本都回退。
    internal static EditorCopySelection _readCodeClipboardSelection(ReadOnlySpan<byte> pickle)
    {
        if (pickle.Length < 8)
        {
            return EditorCopySelection.Unknown;
        }
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(pickle);
        if (payloadLength < 4 || payloadLength > MaxEditorMetadataBytes
            || payloadLength % 4 != 0 || payloadLength > pickle.Length - 4)
        {
            return EditorCopySelection.Unknown;
        }
        ReadOnlySpan<byte> payload = pickle.Slice(4, payloadLength);
        uint entries = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        if (entries > (uint)(payload.Length - 4) / 8)
        {
            return EditorCopySelection.Unknown;
        }

        int offset = 4;
        ReadOnlySpan<byte> metadata = default;
        bool found = false;
        for (uint index = 0; index < entries; index++)
        {
            if (!_readPickleString(payload, ref offset, out var key) || !_readPickleString(payload, ref offset, out var value))
            {
                return EditorCopySelection.Unknown;
            }
            if (MemoryMarshal.Cast<byte, char>(payload[key]).SequenceEqual(VsCodeEditorData.AsSpan()))
            {
                if (found)
                {
                    return EditorCopySelection.Unknown;
                }
                metadata = payload[value];
                found = true;
            }
        }
        if (metadata.IsEmpty || offset != payload.Length)
        {
            return EditorCopySelection.Unknown;
        }

        try
        {
            using var json = JsonDocument.Parse(Encoding.Unicode.GetString(metadata));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out int number) || number != 1
                || !root.TryGetProperty("isFromEmptySelection", out var empty))
            {
                return EditorCopySelection.Unknown;
            }
            if (empty.ValueKind == JsonValueKind.True)
            {
                return EditorCopySelection.Empty;
            }
            if (empty.ValueKind != JsonValueKind.False)
            {
                return EditorCopySelection.Unknown;
            }
            if (root.TryGetProperty("multicursorText", out var parts) && parts.ValueKind == JsonValueKind.Array
                && parts.EnumerateArray().Any(part => part.ValueKind == JsonValueKind.String
                    && part.GetString() is { Length: > 0 } text && text[^1] is '\r' or '\n'))
            {
                return EditorCopySelection.Ambiguous;
            }
            return EditorCopySelection.Confirmed;
        }
        catch (JsonException)
        {
            return EditorCopySelection.Unknown;
        }
    }

    // Pickle 的字符串长度以 UTF-16 码元计，字节区间向上对齐到 4 字节。
    private static bool _readPickleString(ReadOnlySpan<byte> payload, ref int offset, out Range value)
    {
        value = default;
        if (payload.Length - offset < 4)
        {
            return false;
        }
        int units = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]);
        offset += 4;
        if (units < 0 || units > (payload.Length - offset) / 2)
        {
            return false;
        }
        int bytes = units * 2;
        int padded = (bytes + 3) & ~3;
        if (padded > payload.Length - offset)
        {
            return false;
        }
        value = offset..(offset + bytes);
        offset += padded;
        return true;
    }

    // 读取不带扩展名的进程名，进程退出或不可访问时返回空字符串。
    private static string _processName(uint processId)
    {
        if (processId == 0)
        {
            return "";
        }
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "";
        }
    }

    // Visual Studio 和 VS Code 系可用原生剪贴板标记识别部分空选区复制。
    private static bool _hasEditorCopyMarker(string name) =>
        name.Equals("devenv", StringComparison.OrdinalIgnoreCase) || VsCodeEditors.Contains(name);

    // 按 Windows 进程名识别可能在没有选区时复制整行的编辑器。
    internal static bool _isLineCopyEditor(string name) =>
        name.StartsWith("pycharm", StringComparison.OrdinalIgnoreCase) || LineCopyEditors.Contains(name) || VsCodeEditors.Contains(name);

    // 把预先复制好的句柄交给剪贴板。写入成功的句柄由 Windows 接管。
    private static bool _restore(List<(uint Format, nint Handle)> snapshot)
    {
        if (!_emptyClipboard())
        {
            return false;
        }
        bool complete = true;
        for (int i = 0; i < snapshot.Count; i++)
        {
            var entry = snapshot[i];
            if (_setClipboardData(entry.Format, entry.Handle) != 0
                || _setClipboardData(entry.Format, entry.Handle) != 0)
            {
                snapshot[i] = default;
            }
            else
            {
                complete = false;
            }
        }
        return complete;
    }

    // 只释放仍归程序所有的备份句柄，位图和全局内存使用各自的释放函数。
    private static void _freeBackup(List<(uint Format, nint Handle)> snapshot)
    {
        foreach (var (format, handle) in snapshot)
        {
            if (handle != 0)
            {
                if (format == BitmapFormat)
                {
                    _deleteBitmap(handle);
                }
                else
                {
                    _globalFree(handle);
                }
            }
        }
    }

    // 检查修饰键、查词主键和复制、粘贴、退出功能区按键是否仍按住。
    internal static bool _isTriggerKeyPressed(Func<int, bool> isPressed) => TriggerKeys.Any(isPressed);

    // 检查虚拟键当前是否处于按下状态。
    internal static bool _isPressed(int key) => (_getAsyncKeyState(key) & 0x8000) != 0;

    // 用未分配虚拟键和按住的 Alt 构成组合键，避免松开 Alt 时激活菜单。
    internal static void _maskAltMenu() => _sendKeyTap(MenuMaskKey);

    // 通过可选复核后只尝试发送一次，若仅接受按下则补发抬起。
    private static bool _sendKeyTap(ushort key, Func<bool>? canSend = null)
    {
        Input[] inputs = [_key(key, 0), _key(key, KeyUp)];
        int size = Marshal.SizeOf<Input>();
        if (canSend is not null && !canSend())
        {
            return false;
        }
        uint sent = _sendInput(2, inputs, size);
        if (sent == 1)
        {
            _sendInput(1, [inputs[1]], size);
        }
        return true;
    }

    // 构造键盘输入，标记导航区 Insert 的扩展键前缀。
    private static Input _key(ushort key, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new()
        {
            Keyboard = new()
            {
                VirtualKey = key,
                ScanCode = (ushort)_mapVirtualKey(key, 0),
                Flags = key == InsertKey ? flags | KeyExtended : flags,
            },
        },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        internal uint Type;
        internal InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] internal KeyboardInput Keyboard;
        [FieldOffset(0)] internal MouseInput Mouse; // 为 INPUT 联合体保留正确的大小与对齐。
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        internal ushort VirtualKey;
        internal ushort ScanCode;
        internal uint Flags;
        internal uint Time;
        internal nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        internal int X;
        internal int Y;
        internal uint MouseData;
        internal uint Flags;
        internal uint Time;
        internal nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        internal int Type;
        internal int Width;
        internal int Height;
        internal int WidthBytes;
        internal ushort Planes;
        internal ushort BitsPerPixel;
        internal nint Bits;
    }

    [DllImport("user32.dll", EntryPoint = "OpenClipboard")]
    private static extern bool _openClipboard(nint window);

    [DllImport("user32.dll", EntryPoint = "CloseClipboard")]
    private static extern bool _closeClipboard();

    [DllImport("user32.dll", EntryPoint = "EmptyClipboard")]
    private static extern bool _emptyClipboard();

    [DllImport("user32.dll", EntryPoint = "GetClipboardOwner")]
    private static extern nint _clipboardOwner();

    [DllImport("user32.dll", EntryPoint = "GetAncestor")]
    private static extern nint _getAncestor(nint window, uint relation);

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool ChildWindowCallback(nint window, nint parameter);

    // 枚举来源顶层窗口下各层子窗口，可在找到目标进程后提前停止。
    [DllImport("user32.dll", EntryPoint = "EnumChildWindows")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool _enumChildWindows(nint parent, ChildWindowCallback callback, nint parameter);

    [DllImport("user32.dll", EntryPoint = "IsWindowVisible")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool _isWindowVisible(nint window);

    [DllImport("user32.dll", EntryPoint = "IsClipboardFormatAvailable")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool _isClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", EntryPoint = "GetClipboardSequenceNumber")]
    private static extern uint _sequence();

    [DllImport("user32.dll", EntryPoint = "EnumClipboardFormats", SetLastError = true)]
    private static extern uint _nextFormat(uint format);

    [DllImport("user32.dll", EntryPoint = "GetClipboardFormatNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int _formatName(uint format, StringBuilder name, int size);

    [DllImport("user32.dll", EntryPoint = "GetClipboardData")]
    private static extern nint _getClipboardData(uint format);

    [DllImport("user32.dll", EntryPoint = "SetClipboardData")]
    private static extern nint _setClipboardData(uint format, nint memory);

    [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    private static extern short _getAsyncKeyState(int key);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW", ExactSpelling = true)]
    private static extern uint _mapVirtualKey(uint key, uint mapType);

    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint _registerClipboardFormat(string name);

    [DllImport("user32.dll", EntryPoint = "SendInput")]
    private static extern uint _sendInput(uint count, Input[] inputs, int size);

    [DllImport("kernel32.dll", EntryPoint = "GlobalAlloc")]
    private static extern nint _globalAlloc(uint flags, nuint size);

    [DllImport("kernel32.dll", EntryPoint = "GlobalSize")]
    private static extern nuint _globalSize(nint memory);

    [DllImport("kernel32.dll", EntryPoint = "GlobalFlags")]
    private static extern uint _globalFlags(nint memory);

    [DllImport("kernel32.dll", EntryPoint = "GlobalLock")]
    private static extern nint _globalLock(nint memory);

    [DllImport("kernel32.dll", EntryPoint = "GlobalUnlock")]
    private static extern bool _globalUnlock(nint memory);

    [DllImport("kernel32.dll", EntryPoint = "GlobalFree")]
    private static extern nint _globalFree(nint memory);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int _getBitmapInfo(nint bitmap, int length, out BitmapInfo info);

    [DllImport("gdi32.dll", EntryPoint = "DeleteObject")]
    private static extern bool _deleteBitmap(nint bitmap);

    [DllImport("ole32.dll", EntryPoint = "OleDuplicateData")]
    private static extern nint _oleDuplicateData(nint data, ushort format, uint flags);
}
