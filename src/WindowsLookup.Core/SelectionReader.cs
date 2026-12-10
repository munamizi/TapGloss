using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Interop.UIAutomationClient;

namespace WindowsLookup;

public enum CaptureStatus
{
    Selected,
    Copied,
    NoSelection,
    Unavailable,
    Protected,
    TooLong,
    NeedsManualCopy,
}

internal enum ClipboardFallbackMode
{
    None,
    Automatic,
}

// 只记录 UIA 复查的类名、控件类型与比较结果。
internal sealed record FocusComparison(int InitialType, string? CurrentClass, int? CurrentType,
    bool? SameNativeFocus, bool? SameDocumentBranch);

/// <summary>成功读取选区或新复制文本时携带文字，其余状态可携带本地提示。</summary>
public sealed record SelectionCapture(CaptureStatus Status, string? Text = null, string? Detail = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public uint ClipboardSequence { get; internal init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal ClipboardFallbackMode FallbackMode { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool AutomationFocusChecked { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool FocusMovedWithinWindow { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal string? FocusedElementClass { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal FocusComparison? Comparison { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public System.Drawing.Rectangle? SelectionBounds { get; internal init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool IsTerminal { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal nint VerifiedFocus { get; init; }
}

/// <summary>按需读取热键触发时的前台选区。</summary>
public sealed class SelectionReader : IDisposable
{
    public const int MaxTextLength = 1000;
    private const int ControlTypeProperty = 30003;
    private const int NameProperty = 30005;
    private const int ClassNameProperty = 30012;
    private const int IsPasswordProperty = 30019;
    private const int NativeWindowHandleProperty = 30020;
    private const int DocumentControlType = 50030;
    private const int TextControlType = 50020;
    private const int IsTextPatternAvailableProperty = 30040;
    private const int TextPatternId = 10014;
    private const int EditControlType = 50004;
    private const int MenuBarControlType = 50010;
    private const int MenuItemControlType = 50011;
    private const int TabItemControlType = 50019;
    private const int ToolBarControlType = 50021;
    private const int ElementNotAvailable = unchecked((int)0x80040201);
    private static readonly HashSet<string> RibbonWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "NetUIHWND", "NetUIToolWindow", "MsoCommandBarPopup", "MsoCommandBar", "NUIScrollViewer",
    };
    private static readonly Lazy<(IUIAutomation2 Client, IUIAutomationCacheRequest Cache, IUIAutomationTreeWalker Walker)>
        Automation = new(_createAutomation);
    private readonly SemaphoreSlim _captureGate = new(1);
    private readonly SemaphoreSlim _automationGate = new(1);
    private readonly SelectionAutomationWorker? _worker;
    private Task<SelectionCapture>? _automationRead;

    /// <summary>
    /// 创建前台选区读取器，可在独立进程执行 Windows 自动化调用。
    ///
    /// Args:
    ///     workerExecutable - 支持选区读取模式的程序路径，省略时在本进程调用。
    /// Returns:
    ///     SelectionReader - 可执行选区读取的实例。
    /// </summary>
    public SelectionReader(string? workerExecutable = null)
    {
        if (!string.IsNullOrWhiteSpace(workerExecutable))
        {
            _worker = new SelectionAutomationWorker(workerExecutable);
        }
    }

    /// <summary>
    /// 在选区读取子进程中处理父进程发送的窗口句柄。
    ///
    /// Args:
    ///     无。
    /// Returns:
    ///     无返回值，父进程关闭输入后结束。
    /// </summary>
    public static void RunWorker() => SelectionAutomationWorker._respond();

    /// <summary>
    /// 关闭尚在运行的选区读取子进程。
    ///
    /// Args:
    ///     无。
    /// Returns:
    ///     无返回值。
    /// </summary>
    public void Dispose() => _worker?.Dispose();

    /// <summary>
    /// 等待已开始的剪贴板操作收尾，供关闭消息窗口前调用。
    ///
    /// Args:
    ///     无。
    /// Returns:
    ///     无返回值，后台操作关闭剪贴板后任务完成。
    /// </summary>
    public Task FinishClipboardAsync() => ClipboardFallback._waitForIdleAsync();

    /// <summary>
    /// 读取前台选区，必要时尝试一次临时复制。
    ///
    /// 步骤：
    ///     1. 确认来源仍在前台，并限制同时运行的读取。
    ///     2. 在后台读取 UI Automation 选区文字及可用的屏幕位置。
    ///     3. 返回已核验的 UIA 选区，或复查焦点后临时复制。终端只尝试 Ctrl+Insert。
    ///     4. 手动复制重试只读取来源窗口新复制的文本。
    ///
    /// Args:
    ///     sourceWindow - 热键触发时记录的前台窗口句柄
    ///     clipboardWindow - 调用方持有的消息窗口句柄，用于恢复剪贴板
    ///     cancellationToken - 取消本次等待，已开始的临时复制在后台处理完剪贴板
    ///     previousManualSequence - 提示手动复制时的剪贴板序列号，0 表示没有待处理的手动复制
    ///     sourceFocus - 热键触发时的焦点控件句柄，0 表示进入读取时再获取。
    ///     shortcutLabel - 剪贴板超时时提示的快捷键，默认 Alt+T
    /// Returns:
    ///     SelectionCapture - 取词状态、文字、可用的位置和已核验焦点，手动复制提示附带剪贴板序列号。
    /// </summary>
    public async Task<SelectionCapture> CaptureAsync(nint sourceWindow, nint clipboardWindow,
        CancellationToken cancellationToken = default, uint previousManualSequence = 0, nint sourceFocus = 0,
        string shortcutLabel = "Alt+T")
    {
        cancellationToken.ThrowIfCancellationRequested();
        long startedAt = Stopwatch.GetTimestamp();
        SelectionCapture? automationCapture = null;
        nint readFocus = sourceFocus;
        if (!_isCurrentSource(sourceWindow, 0))
        {
            return _finish(new(CaptureStatus.Unavailable, Detail: "来源窗口已切换。"), LookupReason.SourceChanged);
        }
        readFocus = WindowsHotkey.GetFocusedWindow(sourceWindow);
        bool focusMoved = sourceFocus != 0 && readFocus != sourceFocus;
        if (_isNativePassword(readFocus))
        {
            return _finish(_protectedSelection(), LookupReason.EntryProtected);
        }
        bool startedInRibbon = ClipboardFallback._isRibbonFocusInSource(sourceWindow, readFocus);
        if (readFocus != 0 && !ClipboardFallback._isFocusInSource(sourceWindow, readFocus)
                && (previousManualSequence != 0 || !startedInRibbon)
            || focusMoved && previousManualSequence != 0)
        {
            return _finish(ClipboardFallback._unverifiedFocus(), LookupReason.EntryUnverified);
        }
        if (!_captureGate.Wait(0))
        {
            return _finish(new(CaptureStatus.Unavailable, Detail: "正在读取上一处选区。"), LookupReason.CaptureBusy);
        }

        try
        {
            SelectionCapture capture = automationCapture =
                await _readAutomationAsync(sourceWindow, cancellationToken).ConfigureAwait(false);
            if (!_isCurrentSource(sourceWindow, 0))
            {
                return _finish(new(CaptureStatus.Unavailable, Detail: "来源窗口已切换。"), LookupReason.SourceChanged);
            }

            if (capture.Status == CaptureStatus.Protected)
            {
                return _finish(capture, LookupReason.UiaProtected);
            }
            nint currentFocus = WindowsHotkey.GetFocusedWindow(sourceWindow);
            if (!capture.IsTerminal && (ClipboardFallback._isTerminalSource(sourceWindow, readFocus)
                || currentFocus != readFocus && ClipboardFallback._isTerminalSource(sourceWindow, currentFocus)))
            {
                capture = capture with { IsTerminal = true };
            }
            bool currentlyInRibbon = ClipboardFallback._isRibbonFocusInSource(sourceWindow, currentFocus);
            if (capture.Status == CaptureStatus.Selected)
            {
                SelectionCapture confirmed = _confirmSelectedFocus(capture, readFocus, currentFocus,
                    currentlyInRibbon || currentFocus == 0 || ClipboardFallback._isFocusInSource(sourceWindow, currentFocus),
                    _isNativePassword(currentFocus), _isCurrentSource(sourceWindow, 0), currentlyInRibbon);
                LookupReason reason = confirmed.Status switch
                {
                    CaptureStatus.Selected when capture.FocusMovedWithinWindow || currentlyInRibbon => LookupReason.UiaSelectedRibbonRetained,
                    CaptureStatus.Selected => LookupReason.UiaSelected,
                    CaptureStatus.Protected => LookupReason.UiaProtected,
                    _ => LookupReason.UiaFocusUnverified,
                };
                return _finish(confirmed, reason);
            }
            if (_isNativePassword(currentFocus))
            {
                return _finish(_protectedSelection(), LookupReason.UiaProtected);
            }
            if (capture.Status == CaptureStatus.TooLong)
            {
                return _finish(capture, LookupReason.UiaWithoutSelection);
            }

            bool restoreRibbon = previousManualSequence == 0 && !capture.IsTerminal && (startedInRibbon || currentlyInRibbon);
            bool quickProbe = capture.Status == CaptureStatus.NoSelection && !capture.IsTerminal
                && ClipboardFallback._canProbeNoSelection(sourceWindow);
            bool useClipboard = previousManualSequence != 0 || restoreRibbon || quickProbe
                || (capture.FallbackMode == ClipboardFallbackMode.Automatic
                    && (!capture.IsTerminal || capture.Status != CaptureStatus.NoSelection));
            if (previousManualSequence != 0 && !_isCurrentSource(sourceWindow, readFocus, strictFocus: true))
            {
                return _finish(_automationFocusChanged(), LookupReason.UiaFocusUnverified);
            }
            if (!useClipboard)
            {
                return _finish(capture, LookupReason.UiaWithoutSelection);
            }

            SelectionCapture fallback = await ClipboardFallback._withClipboardBudgetAsync(_captureClipboardAsync,
                cancellationToken, shortcutLabel, _finish).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return fallback;

            // 手动重试只读新剪贴板，自动回退根据最近的 UIA 结果继续核对发键目标。
            Task<SelectionCapture> _captureClipboardAsync(CancellationToken token)
            {
                if (previousManualSequence != 0)
                {
                    SelectionCapture manual = ClipboardFallback._readManualCopy(
                        sourceWindow, clipboardWindow, previousManualSequence, readFocus);
                    return Task.FromResult(_finish(capture.IsTerminal ? manual with { IsTerminal = true } : manual,
                        LookupReason.ManualCopy));
                }

                return ClipboardFallback._captureAsync(sourceWindow, clipboardWindow, token, readFocus, quickProbe,
                    recheckFocus: async retryToken => automationCapture =
                        await _readAutomationAsync(sourceWindow, retryToken).ConfigureAwait(false),
                    requireFocusRecheck: restoreRibbon || capture.FocusMovedWithinWindow || currentFocus != readFocus
                        || focusMoved && !capture.AutomationFocusChecked,
                    automationCapture: capture);
            }
        }
        finally
        {
            _captureGate.Release();
        }

        // 记录取词原因及最近的焦点诊断，正文仅返回调用方。
        SelectionCapture _finish(SelectionCapture result, LookupReason reason)
        {
            LookupDiagnostics._record(reason, result.Status, sourceWindow, readFocus, startedAt,
                automationCapture: automationCapture);
            return result;
        }
    }

    // 同源选区可保留，功能区或已移动的焦点交给粘贴流程重新认领。
    internal static SelectionCapture _confirmSelectedFocus(SelectionCapture capture, nint readFocus, nint currentFocus,
        bool focusInSource, bool nativePassword, bool sourceIsCurrent, bool ribbonFocus = false)
    {
        if (!sourceIsCurrent)
        {
            return new(CaptureStatus.Unavailable, Detail: "来源窗口已切换。");
        }
        if (nativePassword)
        {
            return _protectedSelection();
        }
        if (!focusInSource)
        {
            return _automationFocusChanged();
        }
        return capture with
        {
            VerifiedFocus = currentFocus == readFocus && !capture.FocusMovedWithinWindow && !ribbonFocus ? readFocus : 0,
        };
    }

    // 粘贴前复查 UIA 密码和终端状态，只有焦点改变时才要求 UIA 成功核验。
    internal async Task<bool> _isPasteFocusSafeAsync(nint sourceWindow, nint sourceFocus, nint pasteFocus)
    {
        SelectionCapture capture = await _readAutomationAsync(sourceWindow, CancellationToken.None).ConfigureAwait(false);
        return _canPasteAfterAutomationCheck(capture, sourceFocus, pasteFocus);
    }

    // 原生焦点保持一致时允许 UIA 不可用，密码框和终端始终阻止粘贴。
    internal static bool _canPasteAfterAutomationCheck(SelectionCapture capture, nint sourceFocus, nint pasteFocus) =>
        !capture.IsTerminal && capture.Status != CaptureStatus.Protected
        && (sourceFocus == pasteFocus || !capture.FocusMovedWithinWindow
            && (capture.AutomationFocusChecked || capture.Status == CaptureStatus.Selected));

    // 在取词和恢复之间核对前台窗口及可取得的原生焦点。
    internal static bool _isCurrentSource(nint sourceWindow, nint sourceFocus, bool strictFocus = false) =>
        sourceWindow != 0 && sourceWindow == WindowsHotkey._getForegroundWindow()
        && (!strictFocus && sourceFocus == 0
            || WindowsHotkey._tryGetFocusState(sourceWindow, out nint focus, out _) && focus == sourceFocus);

    // UIA 不可用时仍拦截带密码样式的原生编辑框和富文本框。
    internal static bool _isNativePassword(nint focus)
    {
        const int style = -16;
        const int password = 0x20;
        if (focus == 0 || (_getWindowStyle(focus, style) & password) == 0)
        {
            return false;
        }

        string name = _getWindowClass(focus);
        return name.Equals("Edit", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase);
    }

    // 查询原生窗口类名，句柄无效时返回空字符串。
    internal static string _getWindowClass(nint window)
    {
        var className = new StringBuilder(128);
        return window != 0 && _getClassName(window, className, className.Capacity) != 0 ? className.ToString() : "";
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int _getWindowStyle(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int _getClassName(nint window, StringBuilder className, int count);

    // 选区读取请求共用 UIA 子进程，取消收尾时也保持请求串行。
    private async Task<SelectionCapture> _readAutomationAsync(nint sourceWindow, CancellationToken token)
    {
        await _automationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return _worker is null
                ? await _readInProcessAsync(sourceWindow, token).ConfigureAwait(false)
                : await _worker._readAsync(sourceWindow, token).ConfigureAwait(false);
        }
        finally
        {
            _automationGate.Release();
        }
    }

    // 兼容显式选择在本进程读取的调用方，限制同时挂起的 Windows 调用数量。
    private async Task<SelectionCapture> _readInProcessAsync(nint sourceWindow, CancellationToken token)
    {
        if (_automationRead is { IsCompleted: false })
        {
            return _automationUnavailable("来源应用的选区接口仍未响应。");
        }
        _automationRead = Task.Run(() => _readSelection(sourceWindow));
        try
        {
            return await _automationRead.WaitAsync(TimeSpan.FromMilliseconds(900), token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return _automationUnavailable("来源应用的选区接口响应超时。");
        }
    }

    // 在 MTA 中共用自动化客户端、缓存请求和祖先遍历器。
    private static (IUIAutomation2, IUIAutomationCacheRequest, IUIAutomationTreeWalker) _createAutomation()
    {
        var client = (IUIAutomation2)new CUIAutomation8();
        client.ConnectionTimeout = 500;
        client.TransactionTimeout = 800;
        IUIAutomationCacheRequest cache = client.CreateCacheRequest();
        cache.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;
        cache.TreeScope = TreeScope.TreeScope_Element;
        cache.AddProperty(ControlTypeProperty);
        cache.AddProperty(NameProperty);
        cache.AddProperty(ClassNameProperty);
        cache.AddProperty(IsPasswordProperty);
        cache.AddProperty(NativeWindowHandleProperty);
        cache.AddProperty(IsTextPatternAvailableProperty);
        cache.AddPattern(TextPatternId);
        return (client, cache, client.ControlViewWalker);
    }

    // 先加载 UIA 并访问桌面根元素，把取词预算留给来源控件。
    internal static void _prepareAutomation()
    {
        try
        {
            _releaseAutomationObject(Automation.Value.Client.GetRootElement());
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            // 桌面暂不可读时仍发出就绪信号，随后按实际控件处理。
        }
    }

    // 批量读取焦点与祖先缓存，只在使用期内持有本次的 COM 代理。
    internal static SelectionCapture _readSelection(nint sourceWindow)
    {
        var elements = new List<IUIAutomationElement>();
        bool sourceChanged = false;
        bool focusChanged = false;
        bool passwordFocused = false;
        bool currentTerminal = false;
        string initialClass = "";
        int initialControlType = 0;
        string? comparedClass = null;
        int? comparedType = null;
        bool? sameNativeFocus = null;
        bool? sameDocumentBranch = null;
        nint initialNativeFocus = WindowsHotkey.GetFocusedWindow(sourceWindow);
        if (_isNativePassword(initialNativeFocus))
        {
            return _protectedSelection();
        }

        bool startedInRibbon = ClipboardFallback._isRibbonFocusInSource(sourceWindow, initialNativeFocus);
        try
        {
            var (client, cache, walker) = Automation.Value;
            IUIAutomationElement? focused = _track(client.GetFocusedElementBuildCache(cache));
            if (focused is null)
            {
                return _markInitialRibbonFallback(_automationUnavailable(null), startedInRibbon);
            }
            initialClass = focused.CachedClassName ?? "";
            initialControlType = focused.CachedControlType;
            bool numberedTerminalName = ClipboardFallback._isVsCodeEditor(sourceWindow);
            SelectionCapture capture = _scanFocusChain(focused,
                element => _track(walker.GetParentElementBuildCache(element, cache)),
                (element, depth) => _isAutomationTerminal(element, depth == 0, numberedTerminalName),
                _readAutomationElement, _isStillFocused);
            if (passwordFocused)
            {
                return _withFocusedClass(_protectedSelection());
            }
            if (currentTerminal)
            {
                return _withFocusedClass(_automationFocusChanged(sameSource: !sourceChanged) with { IsTerminal = true });
            }
            if (capture.Status is CaptureStatus.Protected or CaptureStatus.TooLong)
            {
                return _withFocusedClass(capture);
            }
            if (sourceChanged || !_isCurrentSource(sourceWindow, 0))
            {
                return _withFocusedClass(_automationFocusChanged() with { IsTerminal = capture.IsTerminal });
            }
            if (focusChanged)
            {
                capture = capture.Status == CaptureStatus.Selected
                    ? capture with { FocusMovedWithinWindow = true }
                    : _automationFocusChanged(sameSource: true) with { IsTerminal = capture.IsTerminal };
            }
            return _withFocusedClass(_markInitialRibbonFallback(capture, startedInRibbon));

            // 复查原生焦点及 UIA 缓存，先拦截密码框、内嵌终端和跨窗口变化。
            bool _isStillFocused(bool selectionRead)
            {
                if (!_tryReadNativeFocus(out _, out _, out _))
                {
                    focusChanged = true;
                    return false;
                }

                try
                {
                    IUIAutomationElement? current = _track(client.GetFocusedElementBuildCache(cache));
                    if (current is null)
                    {
                        return _handleTransientFocus(selectionRead);
                    }

                    comparedClass = current.CachedClassName ?? "";
                    comparedType = current.CachedControlType;
                    passwordFocused = current.CachedIsPassword != 0;
                    if (passwordFocused)
                    {
                        return false;
                    }
                    focusChanged = client.CompareElements(focused, current) == 0;
                    if (focusChanged)
                    {
                        IUIAutomationElement? element = current;
                        for (int depth = 0; element is not null && depth < 12; depth++)
                        {
                            if (element.CachedIsPassword != 0)
                            {
                                passwordFocused = true;
                                return false;
                            }
                            if (_isAutomationTerminal(element, depth == 0, numberedTerminalName))
                            {
                                currentTerminal = true;
                                return false;
                            }
                            if (depth < 11)
                            {
                                element = _track(walker.GetParentElementBuildCache(element, cache));
                            }
                        }
                    }

                    if (!_tryReadNativeFocus(out nint nativeFocus, out bool inMenu, out bool nativeInRibbon))
                    {
                        focusChanged = true;
                        return false;
                    }
                    if (!focusChanged)
                    {
                        return true;
                    }

                    string currentClass = comparedClass;
                    int currentControlType = comparedType.Value;
                    if (selectionRead)
                    {
                        return nativeInRibbon || _canKeepSelectionAfterFocusMove(inMenu, currentClass,
                            currentControlType, focusInSource: true, isPassword: false);
                    }

                    return _acceptStableChildFocus(nativeFocus, true, inMenu, nativeInRibbon, currentClass,
                        currentControlType, () => _verifyDocumentBranch(current, nativeFocus));
                }
                catch (COMException error) when (error.HResult == ElementNotAvailable)
                {
                    return _handleTransientFocus(selectionRead);
                }
            }

            // 以键盘焦点窗口对应的 UIA 元素为边界，核实两个节点的祖先关系，再复核发键目标。
            bool _verifyDocumentBranch(IUIAutomationElement current, nint nativeFocus)
            {
                sameDocumentBranch = false;
                try
                {
                    var owner = _track(client.ElementFromHandleBuildCache(nativeFocus, cache));
                    if (owner is null || !_sameDocumentBranch(focused, current, owner, nativeFocus,
                            element => _track(walker.GetParentElementBuildCache(element, cache)),
                            element => element.CachedNativeWindowHandle, (a, b) => client.CompareElements(a, b) != 0))
                    {
                        return false;
                    }
                    sameDocumentBranch = true;
                    var latestElement = _track(client.GetFocusedElementBuildCache(cache));
                    if (latestElement is null || (passwordFocused = latestElement.CachedIsPassword != 0)
                        || client.CompareElements(current, latestElement) == 0)
                    {
                        return false;
                    }
                    return _tryReadNativeFocus(out nint latest, out bool menu, out bool ribbon)
                        && latest == nativeFocus && !menu && !ribbon;
                }
                catch (Exception error) when (error is COMException or InvalidOperationException)
                {
                    return false;
                }
            }

            // 重新读取原窗口内的原生焦点，拒绝密码框和无关弹窗。
            bool _tryReadNativeFocus(out nint nativeFocus, out bool inMenu, out bool nativeInRibbon)
            {
                nativeFocus = 0;
                inMenu = false;
                nativeInRibbon = false;
                sourceChanged = !_isCurrentSource(sourceWindow, 0);
                if (sourceChanged || !WindowsHotkey._tryGetFocusState(sourceWindow, out nativeFocus, out inMenu))
                {
                    return false;
                }
                sameNativeFocus = nativeFocus != 0 && nativeFocus == initialNativeFocus;
                passwordFocused = _isNativePassword(nativeFocus);
                nativeInRibbon = ClipboardFallback._isRibbonFocusInSource(sourceWindow, nativeFocus);
                return !passwordFocused && (nativeInRibbon || nativeFocus == 0
                    || ClipboardFallback._isFocusInSource(sourceWindow, nativeFocus));
            }

            // UIA 元素暂不可用时，按是否读到选区分别复核原生焦点。
            bool _handleTransientFocus(bool selectionRead)
            {
                focusChanged = true;
                bool safeSource = _tryReadNativeFocus(out nint focus, out bool inMenu, out bool nativeInRibbon);
                return selectionRead
                    ? _canRetainTransientSelection(true, safeSource, inMenu, nativeInRibbon, focus != 0 && focus == initialNativeFocus)
                    : _acceptStableChildFocus(focus, safeSource, inMenu, nativeInRibbon, null, 0);
            }

            // 没有 UIA 选区时，只清除独立子控件内可确认无害的焦点变动标记。
            bool _acceptStableChildFocus(nint nativeFocus, bool safeSource, bool inMenu, bool nativeInRibbon,
                string? currentClass, int currentControlType, Func<bool>? verifyDocumentBranch = null)
            {
                bool verified = _canVerifyStableChildFocus(sourceWindow, initialNativeFocus, nativeFocus,
                    safeSource && !sourceChanged && !passwordFocused && !currentTerminal, inMenu, nativeInRibbon,
                    _getWindowClass(nativeFocus), initialClass, initialControlType, currentClass, currentControlType,
                    verifyDocumentBranch);
                focusChanged = !verified;
                return verified;
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            return _withFocusedClass(_isCurrentSource(sourceWindow, 0)
                ? _markInitialRibbonFallback(_automationUnavailable(_automationErrorDetail(error)), startedInRibbon)
                : _automationFocusChanged());
        }
        finally
        {
            for (int index = elements.Count - 1; index >= 0; index--)
            {
                _releaseAutomationObject(elements[index]);
            }
        }

        // 只附带焦点的结构信息，供父进程关联两次采样。
        SelectionCapture _withFocusedClass(SelectionCapture capture) => capture with
        {
            FocusedElementClass = initialClass,
            Comparison = new(initialControlType, comparedClass, comparedType, sameNativeFocus, sameDocumentBranch),
        };

        // 记录每次从 COM 接口取得的引用，供读取结束时逐一释放。
        IUIAutomationElement? _track(IUIAutomationElement? element)
        {
            if (element is not null)
            {
                elements.Add(element);
            }
            return element;
        }
    }

    // 只有已读到选区且原生焦点归属安全，才容忍同窗口菜单或短暂不可用的 UIA 焦点。
    internal static bool _canRetainTransientSelection(bool selectionRead, bool safeSource, bool inMenu,
        bool nativeInRibbon, bool sameNativeFocus) =>
        selectionRead && safeSource && (inMenu || nativeInRibbon || sameNativeFocus);

    // 键盘焦点须留在同一安全的独立子窗口，才允许 UIA 节点暂不可用、同类更新或画布与工具栏间切换。
    internal static bool _canVerifyStableChildFocus(nint sourceWindow, nint initialNativeFocus, nint nativeFocus,
        bool safeSource, bool inMenu, bool nativeInRibbon, string nativeFocusClass, string initialClass,
        int initialControlType, string? currentClass, int currentControlType, Func<bool>? verifyDocumentBranch = null)
    {
        if (!safeSource || inMenu || nativeInRibbon
            || initialNativeFocus == 0 || initialNativeFocus == sourceWindow || nativeFocus != initialNativeFocus)
        {
            return false;
        }

        if (currentClass is null || currentClass == initialClass
            || _canKeepSelectionAfterFocusMove(false, currentClass, currentControlType, focusInSource: true, isPassword: false))
        {
            return true;
        }

        // 画布与无类名碎片互切或从工具栏返回时，新的节点不能是编辑框。
        return currentControlType != EditControlType
            && ((currentClass.Length == 0 && initialClass == nativeFocusClass)
                || (initialClass.Length == 0 && currentClass == nativeFocusClass)
                || _canKeepSelectionAfterFocusMove(false, initialClass, initialControlType, focusInSource: true, isPassword: false)
                || ((currentControlType == DocumentControlType
                    || (initialControlType == DocumentControlType && currentControlType == TextControlType))
                    && verifyDocumentBranch?.Invoke() == true));
    }

    // 两个节点必须位于同一条通向原生焦点控件的祖先链；遇到另一原生子窗口即停止。
    internal static bool _sameDocumentBranch<T>(T initial, T current, T owner, nint nativeFocus,
        Func<T, T?> parent, Func<T, nint> handle, Func<T, T, bool> same) where T : class
    {
        return _reachesOwnerVia(current, initial) || _reachesOwnerVia(initial, current);

        // 从下往上依次遇到另一个采样节点及原生控件，才能确认关系。
        bool _reachesOwnerVia(T start, T other)
        {
            bool found = false;
            T? node = start;
            for (int depth = 0; node is not null && depth < 12; depth++)
            {
                nint hwnd = handle(node);
                if (hwnd != 0 && hwnd != nativeFocus) return false;
                found |= same(node, other);
                if (same(node, owner)) return found;
                if (depth < 11) node = parent(node);
            }
            return false;
        }
    }

    // 初始功能区的空读结果进入松键恢复，保留受保护、终端和过长等终止结果。
    internal static SelectionCapture _markInitialRibbonFallback(SelectionCapture capture, bool startedInRibbon) =>
        startedInRibbon && !capture.IsTerminal && capture.Status is (CaptureStatus.NoSelection or CaptureStatus.Unavailable)
            ? capture with
            {
                FallbackMode = ClipboardFallbackMode.Automatic,
                FocusMovedWithinWindow = true,
                AutomationFocusChecked = false,
            }
            : capture;

    // UIA 统一通过 COM 错误码区分控件失效与接口不可访问。
    private static string _automationErrorDetail(Exception error) => error.HResult == ElementNotAvailable
        ? "来源控件已关闭或切换。" : "来源应用的选区接口不可访问。";

    // 只释放本次 UIA 调用取得的 COM 对象引用。
    private static void _releaseAutomationObject(object? value)
    {
        if (value is not null)
        {
            Marshal.ReleaseComObject(value);
        }
    }

    // 即使已取得选区，也检查剩余祖先以识别内嵌终端。
    internal static SelectionCapture _scanFocusChain<T>(T focused, Func<T, T?> getParent,
        Func<T, int, bool> isTerminal, Func<T, bool, SelectionCapture?> readElement, Func<bool, bool> isStillFocused)
        where T : class
    {
        bool terminal = false;
        bool emptySelection = false;
        bool selectionRead = false;
        try
        {
            T? element = focused;
            for (int depth = 0; element is not null && depth < 12; depth++)
            {
                terminal |= isTerminal(element, depth);
                // 隐藏输入框的空选区不代表终端画布也没有选区。
                SelectionCapture? capture = readElement(element, terminal || !emptySelection);
                switch (capture?.Status)
                {
                    case CaptureStatus.NoSelection:
                        emptySelection = true;
                        break;
                    case CaptureStatus.Selected:
                        selectionRead = true;
                        try
                        {
                            for (int ancestorDepth = depth + 1; !terminal && ancestorDepth < 12; ancestorDepth++)
                            {
                                element = getParent(element!);
                                if (element is null)
                                {
                                    break;
                                }
                                terminal = isTerminal(element, ancestorDepth);
                            }
                        }
                        catch (Exception ex) when (ex is COMException or InvalidOperationException)
                        {
                            // 已读取选区时保留文本，粘贴前仍会检查当时可访问的焦点与祖先。
                        }
                        return (isStillFocused(true) ? capture! : _automationFocusChanged()) with { IsTerminal = terminal };
                    case not null:
                        return terminal ? capture! with { IsTerminal = true } : capture!;
                }
                if (depth < 11)
                {
                    element = getParent(element);
                }
            }

            if (terminal)
            {
                return isStillFocused(false)
                    ? _automationUnavailable(null) with { IsTerminal = true, AutomationFocusChecked = true }
                    : _automationFocusChanged() with { IsTerminal = true };
            }
            if (!isStillFocused(false))
            {
                return _automationFocusChanged();
            }
            return emptySelection
                ? new(CaptureStatus.NoSelection) { AutomationFocusChecked = true }
                : _automationUnavailable(null) with { AutomationFocusChecked = true };
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            string detail = _automationErrorDetail(ex);
            SelectionCapture fallback = emptySelection || selectionRead
                ? new(CaptureStatus.Unavailable, Detail: detail) : _automationUnavailable(detail);
            return terminal ? fallback with { IsTerminal = true } : fallback;
        }
    }

    // 先核对密码属性，再通过缓存的 TextPattern 读取选区文本和位置。
    private static SelectionCapture? _readAutomationElement(IUIAutomationElement element, bool readText)
    {
        if (element.CachedIsPassword != 0)
        {
            return _protectedSelection();
        }
        if (!readText || element.GetCachedPropertyValue(IsTextPatternAvailableProperty) is not true)
        {
            return null;
        }

        object? pattern = element.GetCachedPattern(TextPatternId);
        IUIAutomationTextRangeArray? selection = null;
        try
        {
            if (pattern is not IUIAutomationTextPattern textPattern
                || textPattern.SupportedTextSelection == SupportedTextSelection.SupportedTextSelection_None)
            {
                return null;
            }
            selection = textPattern.GetSelection();
            if (selection is null)
            {
                return new(CaptureStatus.NoSelection);
            }
            return _readRanges(selection);
        }
        finally
        {
            _releaseAutomationObject(selection);
            _releaseAutomationObject(pattern);
        }
    }

    // 按原顺序拼接选区，保留最后一个含文字的范围用于浮窗定位。
    private static SelectionCapture _readRanges(IUIAutomationTextRangeArray selection)
    {
        var selected = new StringBuilder();
        IUIAutomationTextRange? lastRange = null;
        try
        {
            int length = selection.Length;
            for (int index = 0; index < length; index++)
            {
                IUIAutomationTextRange? range = selection.GetElement(index);
                try
                {
                    string part = range?.GetText(MaxTextLength + 1) ?? "";
                    if (part.Length == 0)
                    {
                        continue;
                    }
                    if (selected.Length > 0)
                    {
                        selected.Append('\n');
                    }
                    if (selected.Length + part.Length > MaxTextLength)
                    {
                        return new(CaptureStatus.TooLong, Detail: "一次最多处理 1000 个字符。");
                    }
                    selected.Append(part);
                    _releaseAutomationObject(lastRange);
                    lastRange = range;
                    range = null;
                }
                finally
                {
                    _releaseAutomationObject(range);
                }
            }
            string text = selected.ToString().Trim();
            return text.Length == 0 ? new(CaptureStatus.NoSelection)
                : new(CaptureStatus.Selected, text) { SelectionBounds = _readSelectionBounds(lastRange!) };
        }
        finally
        {
            _releaseAutomationObject(lastRange);
        }
    }

    // 只在焦点是输入控件时读取终端标签，祖先按组件类名识别。
    private static bool _isAutomationTerminal(IUIAutomationElement element, bool focused, bool numberedTerminalName)
    {
        bool isEdit = focused && element.CachedControlType == EditControlType;
        return _matchesTerminalControl(element.CachedClassName ?? "", isEdit ? element.CachedName ?? "" : "",
            isEdit, numberedTerminalName);
    }

    // 匹配终端组件类和输入框标签，编号形式只用于已知的 VS Code 系进程。
    internal static bool _matchesTerminalControl(string className, string focusedName, bool isEdit, bool numberedTerminalName) =>
        className.Equals("xterm", StringComparison.OrdinalIgnoreCase)
        || className.StartsWith("xterm-", StringComparison.OrdinalIgnoreCase)
        || className.StartsWith("xterm ", StringComparison.OrdinalIgnoreCase)
        || className.Equals("JediTermPanel", StringComparison.OrdinalIgnoreCase)
        || isEdit && (focusedName.Equals("Terminal input", StringComparison.OrdinalIgnoreCase)
            || focusedName == "终端输入" || numberedTerminalName && _isNumberedTerminalLabel(focusedName));

    // VS Code 用终端编号开头，可追加标题或无障碍说明。
    private static bool _isNumberedTerminalLabel(string name)
    {
        int index = name.StartsWith("Terminal ", StringComparison.OrdinalIgnoreCase) ? "Terminal ".Length
            : name.StartsWith("终端", StringComparison.Ordinal) ? "终端".Length : 0;
        if (index == 0)
        {
            return false;
        }
        while (index < name.Length && name[index] == ' ')
        {
            index++;
        }
        int firstDigit = index;
        while (index < name.Length && char.IsAsciiDigit(name[index]))
        {
            index++;
        }
        return index > firstDigit && (index == name.Length || name[index] is ',' or '，' or '\r' or '\n'
            || name.AsSpan(index).StartsWith(" environment is stale,", StringComparison.Ordinal)
            || name.AsSpan(index).StartsWith(" 环境已过时，", StringComparison.Ordinal));
    }

    // 菜单模式或功能区可以暂时接管同窗口的焦点，密码框和其他窗口不能保留原选区。
    internal static bool _canKeepSelectionAfterFocusMove(bool inMenu, string? className, int controlType,
        bool focusInSource, bool isPassword) =>
        focusInSource && !isPassword && (inMenu || _isRibbonWindowClass(className)
            || controlType is MenuBarControlType or MenuItemControlType or TabItemControlType or ToolBarControlType);

    // 匹配 Office 功能区、浮动迷你工具栏和命令栏的宿主窗口类。
    internal static bool _isRibbonWindowClass(string? name) =>
        name is not null && RibbonWindowClasses.Contains(name);

    // 同窗口焦点变化允许松键后重验，跨窗口仍直接失败。
    internal static SelectionCapture _automationFocusChanged(bool sameSource = false) =>
        new(CaptureStatus.Unavailable, Detail: "读取时输入焦点已切换。")
        {
            FallbackMode = sameSource ? ClipboardFallbackMode.Automatic : ClipboardFallbackMode.None,
            FocusMovedWithinWindow = sameSource,
        };

    // 密码控件不进入剪贴板降级。
    private static SelectionCapture _protectedSelection() =>
        new(CaptureStatus.Protected, Detail: "此控件包含受保护文本。");

    // 终端没有 UIA 选区时停止，不发送可能中断命令的 Ctrl+C。
    internal static SelectionCapture _terminalNeedsSelection() =>
        new(CaptureStatus.Unavailable, Detail: "终端没有提供可读取的选区。为避免中断命令，已停止自动复制。")
        {
            IsTerminal = true,
        };

    // UIA 无法取得结果时交给剪贴板，取词入口会再次核对来源，复制前会复查原生密码框。
    internal static SelectionCapture _automationUnavailable(string? detail) =>
        new(CaptureStatus.Unavailable, Detail: detail) { FallbackMode = ClipboardFallbackMode.Automatic };

    // 无法定位时仍保留已读取的文字。
    private static System.Drawing.Rectangle? _readSelectionBounds(IUIAutomationTextRange range)
    {
        try
        {
            return _lastVisibleBounds(range.GetBoundingRectangles());
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            return null;
        }
    }

    // 每四个值构成一个物理像素矩形，从最后一条有效可见行开始查找。
    internal static System.Drawing.Rectangle? _lastVisibleBounds(double[]? rectangles)
    {
        if (rectangles is null || rectangles.Length < 4 || rectangles.Length % 4 != 0)
        {
            return null;
        }

        for (int index = rectangles.Length - 4; index >= 0; index -= 4)
        {
            double left = Math.Floor(rectangles[index]);
            double top = Math.Floor(rectangles[index + 1]);
            double width = rectangles[index + 2];
            double height = rectangles[index + 3];
            double right = Math.Ceiling(rectangles[index] + width);
            double bottom = Math.Ceiling(rectangles[index + 1] + height);
            if (width > 0 && height > 0 && left >= int.MinValue && top >= int.MinValue
                && right <= int.MaxValue && bottom <= int.MaxValue
                && right > left && bottom > top && right - left <= int.MaxValue && bottom - top <= int.MaxValue)
            {
                return System.Drawing.Rectangle.FromLTRB((int)left, (int)top, (int)right, (int)bottom);
            }
        }
        return null;
    }
}
