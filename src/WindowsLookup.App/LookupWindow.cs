using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace WindowsLookup.App;

/// <summary>以 WinUI 卡片样式展示译文、单词音标及查词状态。</summary>
internal sealed partial class LookupWindow : Window
{
    private const int ExtendedStyle = -20;
    private const int OwnerIndex = -8;
    private const uint OwnerRelation = 4;
    private const int ToolWindowStyle = 0x80;
    private const int AppWindowStyle = 0x40000;
    private const int NoActivateStyle = 0x08000000;
    private const int DisableDwmTransitions = 3;
    private const int DwmCornerPreference = 33;
    private const int DwmRoundCorners = 2;
    private const uint ForegroundChanged = 0x0003;
    private const uint WindowCloaked = 0x8017;
    private const uint WindowUncloaked = 0x8018;
    private const string CopyGlyph = "\uE8C8";
    private const string CopiedGlyph = "\uE73E";
    private const string CopyLabel = "复制译文";
    private const string ReplaceGlyph = "\uE8C6";
    private const string ReplaceLabel = "替换选中文字";
    private readonly nint _desktopOwner;
    private readonly OutsideClickWatcher _outsideClicks;
    private readonly DispatcherQueueTimer? _desktopWatcher;
    private readonly WinEventCallback _desktopEvent;
    private nint _foregroundHook;
    private nint _cloakHook;
    private bool _desktopManagedByShell;
    private int _desktopPolls;
    private readonly TextBlock _heading = new() { IsTextSelectionEnabled = true };
    private readonly TextBlock _body = new() { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
    private readonly Button _speak = new();
    private readonly Button _copy = new() { Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _copyIcon = new() { Glyph = CopyGlyph, FontSize = 12 };
    private readonly Button _replace = new() { Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _replaceIcon = new() { Glyph = ReplaceGlyph, FontSize = 12 };
    private readonly DispatcherQueueTimer _copyFeedbackTimer;
    private Func<CancellationToken, Task<bool>>? _copyAction;
    private CancellationTokenSource? _copyRequest;
    private Func<CancellationToken, Task<string?>>? _replaceAction;
    private CancellationTokenSource? _replaceRequest;
    private readonly TextBlock _notice = new() { Visibility = Visibility.Collapsed };
    private Action? _speakAction;
    private Point _lastAnchor;
    private Rectangle? _lastSelectionBounds;
    private int _lastWidth = MinCardWidth;
    private int _lastHeight;
    private int _clientHeightOffset;
    private uint _clientHeightDpi;
    private bool _hasLoadedOnce;
    private bool _closing;

    /// <summary>
    /// 通过隐藏宿主创建不抢焦点的浮窗，由 Windows 管理桌面切换。
    ///
    /// Args:
    ///     desktopId - 触发查词时来源窗口所属的虚拟桌面。
    ///     sourceWindow - 热键触发时的前台窗口句柄。
    /// Returns:
    ///     LookupWindow - 可重复显示的查词浮窗。
    /// </summary>
    internal LookupWindow(Guid desktopId, nint sourceWindow)
    {
        DesktopId = desktopId;
        Title = "TapGloss";
        _desktopOwner = _createDesktopOwner(Handle);
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.IsAlwaysOnTop = true;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsResizable = false;
        presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        _configureWindowFrame();
        if (_desktopOwner == 0)
        {
            _excludeFromTaskbar();
        }
        _ensureNoActivateStyle();
        _outsideClicks = new OutsideClickWatcher(DispatcherQueue, Handle,
            (target, _, _) => _dismissFromUi(keepManualCopy: target != 0 && target == SourceWindow));
        SourceWindow = sourceWindow;
        _desktopEvent = _onDesktopEvent;
        if (desktopId != Guid.Empty)
        {
            _desktopWatcher = DispatcherQueue.CreateTimer();
            _desktopWatcher.Tick += (_, _) =>
            {
                if (++_desktopPolls == 15)
                {
                    _desktopWatcher.Interval = TimeSpan.FromMilliseconds(750);
                }
                _updateDesktopVisibility();
            };
        }

        _copyFeedbackTimer = DispatcherQueue.CreateTimer();
        _copyFeedbackTimer.Interval = TimeSpan.FromMilliseconds(1200);
        _copyFeedbackTimer.IsRepeating = false;
        _copyFeedbackTimer.Tick += (_, _) => _resetCopyFeedback();
        Content = _buildLayout();
        SystemBackdrop = new MicaBackdrop();
        _speak.Click += (_, _) => _speakAction?.Invoke();
        _copy.Click += (_, _) => _ = _copyResultAsync();
        _replace.Click += (_, _) => _ = _replaceResultAsync();
        AppWindow.Closing += (_, args) =>
        {
            if (!_closing)
            {
                args.Cancel = true;
                _dismissFromUi();
            }
        };
    }

    internal event Action<bool>? Dismissed;
    internal nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);
    internal bool IsVisible => AppWindow.IsVisible && !VirtualDesktop._isShellCloaked(Handle);
    internal Guid DesktopId { get; }
    internal nint SourceWindow { get; set; }

    // 更新本次状态与操作，按内容自适应窗口宽高并保留原应用焦点。
    internal void _display(Point anchor, string heading, string body, Action? speak = null,
        Rectangle? selectionBounds = null, Func<CancellationToken, Task<bool>>? copy = null,
        Func<CancellationToken, Task<string?>>? replace = null)
    {
        _resetHeaderActions();
        _copyAction = copy;
        _replaceAction = replace;
        _copy.Visibility = copy is not null ? Visibility.Visible : Visibility.Collapsed;
        _replace.Visibility = replace is not null ? Visibility.Visible : Visibility.Collapsed;
        bool hasActions = copy is not null || replace is not null;
        _statusActions.Visibility = hasActions ? Visibility.Visible : Visibility.Collapsed;
        _statusTop.ColumnSpacing = hasActions ? ActionColumnSpacing : 0;
        _lastAnchor = anchor;
        _lastSelectionBounds = selectionBounds;
        _scroll.ChangeView(null, 0, null, disableAnimation: true);
        _speakAction = speak;
        _speak.Visibility = speak is not null ? Visibility.Visible : Visibility.Collapsed;
        _notice.Visibility = Visibility.Collapsed;

        if (speak is not null)
        {
            _applyWordState(heading, body);
        }
        else
        {
            _applyGeneralState(heading, body);
        }

        _actions.Visibility = Visibility.Collapsed;
        _updateDragRegion(speak is not null);
        _placeWithFittedSize(anchor);
        _updateDesktopVisibility();
    }

    // 创建始终隐藏的同线程宿主，让已显示的浮窗参加虚拟桌面切换。
    private static nint _createDesktopOwner(nint popup)
    {
        // 隐藏的普通顶层窗口可以屏蔽任务栏按钮，同时保留浮窗的桌面归属。
        nint owner = _createWindow(0, "STATIC", null, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        if (owner != 0)
        {
            _setWindowLong(popup, OwnerIndex, owner);
            if (_getWindowOwner(popup, OwnerRelation) == owner)
            {
                return owner;
            }
            _destroyWindow(owner);
        }

        Trace.TraceWarning("译文窗口无法创建虚拟桌面宿主。");
        return 0;
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint _createWindow(uint extendedStyle, string className, string? title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", EntryPoint = "GetWindow")]
    private static extern nint _getWindowOwner(nint window, uint relation);

    [DllImport("user32.dll", EntryPoint = "DestroyWindow")]
    private static extern bool _destroyWindow(nint window);

    // 隐藏宿主不可用时，用窗口样式保留仅托盘的使用方式。
    private void _excludeFromTaskbar()
    {
        try
        {
            AppWindow.IsShownInSwitchers = false;
        }
        catch (NotImplementedException)
        {
            // Shell 接口不可用时，用 Windows 的工具窗口样式屏蔽任务栏按钮。
            nint handle = Handle;
            nint style = _getWindowLong(handle, ExtendedStyle);
            _setWindowLong(handle, ExtendedStyle, (style | ToolWindowStyle) & ~AppWindowStyle);
        }
    }

    // 在等待首次显示或系统尚未接管时监听桌面变化，定时器补查遗漏的通知。
    private void _startDesktopTracking()
    {
        if (_desktopWatcher is not { IsRunning: false })
        {
            return;
        }

        _foregroundHook = _setWinEventHook(ForegroundChanged, ForegroundChanged, 0, _desktopEvent, 0, 0, 0);
        _cloakHook = _setWinEventHook(WindowCloaked, WindowUncloaked, 0, _desktopEvent, 0, 0, 0);
        _desktopPolls = 0;
        _desktopWatcher.Interval = TimeSpan.FromMilliseconds(100);
        _desktopWatcher.Start();
    }

    // 关闭查询时停止消息监听，并忽略已排队的旧通知。
    private void _stopDesktopTracking()
    {
        _desktopWatcher?.Stop();
        if (_foregroundHook != 0)
        {
            _unhookWinEvent(_foregroundHook);
            _foregroundHook = 0;
        }
        if (_cloakHook != 0)
        {
            _unhookWinEvent(_cloakHook);
            _cloakHook = 0;
        }
    }

    // 遮蔽通知在窗口线程交付，收到后立即核对来源桌面。
    private void _onDesktopEvent(nint hook, uint kind, nint window, int objectId, int childId, uint thread, uint time)
    {
        if (objectId == 0 && childId == 0
            && (hook == _foregroundHook && kind == ForegroundChanged
                || hook == _cloakHook && window == SourceWindow))
        {
            _updateDesktopVisibility();
        }
    }

    // 首次只在查询来源桌面显示，确认归属后由 Windows 随桌面一起合成浮窗。
    private void _updateDesktopVisibility()
    {
        if (_desktopManagedByShell || _checkShellDesktop())
        {
            return;
        }

        bool? onCurrentDesktop = DesktopId == Guid.Empty ? true : VirtualDesktop._isCurrent(DesktopId, SourceWindow);
        if (onCurrentDesktop == true && !AppWindow.IsVisible)
        {
            AppWindow.Show(activateWindow: false);
            _ensureNoActivateStyle();
            _outsideClicks._start();
            if (_checkShellDesktop())
            {
                return;
            }
        }
        else if (onCurrentDesktop == false && AppWindow.IsVisible)
        {
            // 系统未接管时，切走即收起本次查词，避免返回时再补弹。
            _dismiss(keepManualCopy: false);
            return;
        }

        _startDesktopTracking();
    }

    // 只有系统确认浮窗归属于原桌面后，才撤下本应用的桌面监听。
    private bool _checkShellDesktop()
    {
        if (!AppWindow.IsVisible || (DesktopId != Guid.Empty
            && (_desktopOwner == 0 || VirtualDesktop._getDesktopId(Handle) != DesktopId)))
        {
            return false;
        }

        _desktopManagedByShell = true;
        _stopDesktopTracking();
        return true;
    }

    private delegate void WinEventCallback(nint hook, uint kind, nint window, int objectId, int childId,
        uint thread, uint time);

    [DllImport("user32.dll", EntryPoint = "SetWinEventHook")]
    private static extern nint _setWinEventHook(uint min, uint max, nint module, WinEventCallback callback,
        uint process, uint thread, uint flags);

    [DllImport("user32.dll", EntryPoint = "UnhookWinEvent")]
    private static extern bool _unhookWinEvent(nint hook);

    // 使用 Windows 原生圆角和边框，并保持浮窗独立显隐时的快速响应。
    private void _configureWindowFrame()
    {
        int corners = DwmRoundCorners;
        _setDwmWindowAttribute(Handle, DwmCornerPreference, ref corners, sizeof(int));

        int disabled = 1;
        int result = _setDwmWindowAttribute(Handle, DisableDwmTransitions, ref disabled, sizeof(int));
        if (result < 0)
        {
            Trace.TraceWarning("译文窗口无法禁用系统过渡（{0:X8}）。", result);
        }
    }

    [DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")]
    private static extern int _setDwmWindowAttribute(nint window, int attribute, ref int value, int valueSize);

    // 创建和显示后都复核不激活样式，WinUI 清除该位时重新设置。
    private void _ensureNoActivateStyle()
    {
        nint handle = Handle;
        nint style = _getWindowLong(handle, ExtendedStyle);
        if ((style & NoActivateStyle) == 0)
        {
            _setWindowLong(handle, ExtendedStyle, style | NoActivateStyle);
        }
    }

    // 读取窗口的指针宽度属性。
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", ExactSpelling = true)]
    private static extern nint _getWindowLong(nint window, int index);

    // 设置指针宽度的窗口属性，用于宿主句柄和扩展样式。
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", ExactSpelling = true)]
    private static extern nint _setWindowLong(nint window, int index, nint value);

    // 收起浮窗并清理本次交互，包括已被系统遮蔽的浮窗。
    internal void _hide()
    {
        _resetHeaderActions();
        _stopDesktopTracking();
        _outsideClicks._stop();
        _loadingRing.IsActive = false;
        if (_desktopManagedByShell || AppWindow.IsVisible)
        {
            AppWindow.Hide();
        }
        _desktopManagedByShell = false;
        _speakAction = null;
    }

    // 复制由用户点击触发，换结果或关窗时取消尚未开始的写入并忽略旧反馈。
    private async Task _copyResultAsync()
    {
        if (_copyAction is not { } copy || _copyRequest is not null || _replaceRequest is not null)
        {
            return;
        }
        using var request = new CancellationTokenSource();
        _copyRequest = request;
        bool copied = false;
        try
        {
            copied = await copy(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error)
        {
            Trace.TraceWarning("复制译文失败（{0}）。", error.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_copyRequest, request))
            {
                _copyRequest = null;
            }
        }

        if (request.IsCancellationRequested || !IsVisible)
        {
            return;
        }
        try
        {
            _resetCopyFeedback();
            if (!copied)
            {
                _showNotice("无法复制译文，剪贴板正被占用。");
                return;
            }
            _copyIcon.Glyph = CopiedGlyph;
            ToolTipService.SetToolTip(_copy, "已复制");
            _copyFeedbackTimer.Start();
            if (_notice.Visibility == Visibility.Visible)
            {
                _notice.Visibility = Visibility.Collapsed;
                _actions.Visibility = Visibility.Collapsed;
                _placeWithFittedSize(_lastAnchor);
            }
        }
        catch (Exception error)
        {
            Trace.TraceWarning("复制状态显示失败（{0}）。", error.GetType().Name);
        }
    }

    // 每个结果同时只接受一次替换，关窗前失败时在本卡片内显示原因。
    private async Task _replaceResultAsync()
    {
        if (_replaceAction is not { } replace || _replaceRequest is not null)
        {
            return;
        }
        _copyRequest?.Cancel();
        using var request = new CancellationTokenSource();
        _replaceRequest = request;
        try
        {
            string? error = await replace(request.Token);
            if (error is not null && !request.IsCancellationRequested && IsVisible)
            {
                _showNotice(error);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Trace.TraceWarning("替换提示未完成（{0}）。", error.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_replaceRequest, request))
            {
                _replaceRequest = null;
            }
        }
    }

    // 取消旧结果的按钮请求，清除回调、复制反馈和按钮命中区。
    private void _resetHeaderActions()
    {
        _copyRequest?.Cancel();
        _copyRequest = null;
        _copyAction = null;
        _replaceRequest?.Cancel();
        _replaceRequest = null;
        _replaceAction = null;
        _copy.Visibility = Visibility.Collapsed;
        _replace.Visibility = Visibility.Collapsed;
        _statusActions.Visibility = Visibility.Collapsed;
        _statusTop.ColumnSpacing = 0;
        _nonClientPointer?.ClearRegionRects(NonClientRegionKind.Passthrough);
        _resetCopyFeedback();
    }

    // 恢复复制图标和提示，无需重新显示或关闭浮窗。
    private void _resetCopyFeedback()
    {
        _copyFeedbackTimer.Stop();
        _copyIcon.Glyph = CopyGlyph;
        ToolTipService.SetToolTip(_copy, CopyLabel);
    }

    // 在操作区旁显示错误，并按需重新适配窗口尺寸以保证提示完整可见。
    internal void _showNotice(string message)
    {
        _notice.Text = message;
        _notice.Visibility = Visibility.Visible;
        _actions.Visibility = Visibility.Visible;
        if (IsVisible)
        {
            _placeWithFittedSize(_lastAnchor);
        }
    }

    // 先关 WinUI 浮窗，再销毁同线程的隐藏宿主。
    internal void _close()
    {
        _resetHeaderActions();
        _stopDesktopTracking();
        _outsideClicks.Dispose();
        _root.LayoutUpdated -= _syncDragRegionAfterLayout;
        _closing = true;
        Close();
        if (_desktopOwner != 0)
        {
            _destroyWindow(_desktopOwner);
        }
    }

    // 配置单词结果的层次：主词条、紧邻音标与同排朗读按钮、下方词义正文。
    private void _applyWordState(string word, string body)
    {
        (string meaning, string? phonetic) = _splitWordBody(body);
        _wordHeader.Visibility = Visibility.Visible;
        _statusHeader.Visibility = Visibility.Collapsed;
        _loadingRing.IsActive = false;
        _heading.Text = word;
        if (phonetic is not null)
        {
            _phonetic.Text = phonetic;
            _phoneticBadge.Visibility = Visibility.Visible;
        }
        else
        {
            _phonetic.Text = "";
            _phoneticBadge.Visibility = Visibility.Collapsed;
        }

        _bodyCard.ClearValue(FrameworkElement.StyleProperty);
        _body.Margin = new Thickness(0, 0, 2, 0);
        _applyOptionalStyle(_body, "LookupMeaningStyle");
        _body.Text = meaning;
    }

    // 配置短语译文、加载中和异常提示的视觉状态。
    private void _applyGeneralState(string heading, string body)
    {
        _wordHeader.Visibility = Visibility.Collapsed;
        _statusHeader.Visibility = Visibility.Visible;
        _statusTitle.Text = heading;

        if (heading == "正在查词")
        {
            _loadingRing.IsActive = true;
            _loadingRing.Visibility = Visibility.Visible;
            _statusIcon.Visibility = Visibility.Collapsed;
            _statusDivider.Visibility = Visibility.Collapsed;
            _bodyCard.ClearValue(FrameworkElement.StyleProperty);
            _body.Margin = new Thickness(0, 0, 2, 0);
            _applyOptionalStyle(_body, "LookupBodySecondaryStyle");
        }
        else if (heading == "译文")
        {
            _loadingRing.IsActive = false;
            _loadingRing.Visibility = Visibility.Collapsed;
            _statusIcon.Visibility = Visibility.Collapsed;
            _statusDivider.Visibility = Visibility.Visible;
            _bodyCard.ClearValue(FrameworkElement.StyleProperty);
            _body.Margin = new Thickness(0, 0, 2, 0);
            _applyOptionalStyle(_body, "LookupPhraseMeaningStyle");
        }
        else
        {
            _loadingRing.IsActive = false;
            _loadingRing.Visibility = Visibility.Collapsed;
            _statusIcon.Glyph = heading == "查词失败"
                ? "\uEA39"
                : heading == "需要 DeepSeek API Key" ? "\uE8D7" : "\uE946";
            _applyOptionalStyle(_statusIcon, heading == "查词失败"
                ? "LookupStatusIconErrorStyle"
                : heading == "需要 DeepSeek API Key" ? "LookupStatusIconCautionStyle" : "LookupStatusIconInfoStyle");
            _statusIcon.Visibility = Visibility.Visible;
            _statusDivider.Visibility = Visibility.Collapsed;
            _bodyCard.ClearValue(FrameworkElement.StyleProperty);
            _body.Margin = new Thickness(0, 0, 2, 0);
            _applyOptionalStyle(_body, "LookupStatusBodyStyle");
        }

        _body.Text = body;
    }

    // 临时按末尾 /.../ 行拆分词义和美式音标，便于独立排版；后续可改由 Codex 显式传参。
    private static (string Meaning, string? Phonetic) _splitWordBody(string body)
    {
        int lastBreak = body.LastIndexOf('\n');
        if (lastBreak > 0)
        {
            string tail = body[(lastBreak + 1)..].Trim();
            if (tail.Length >= 3 && tail[0] == '/' && tail[^1] == '/')
            {
                string head = body[..lastBreak].TrimEnd('\r', '\n');
                if (!string.IsNullOrWhiteSpace(head))
                {
                    return (head, tail);
                }
            }
        }
        return (body, null);
    }

    // 按内容测算紧凑卡片宽度，短文本紧凑收拢，长文本放宽至上限以提升可读性。
    private int _measureTargetWidth()
    {
        double maxInner = MaxCardWidth - HorizontalPadding;
        // 状态标题所在的 Grid 会同时测量可见的复制按钮和列间距。
        _headerHost.Measure(new Windows.Foundation.Size(maxInner, double.PositiveInfinity));
        double headerWidth = _headerHost.DesiredSize.Width;

        double bodyCardPadding = _bodyCard.BorderThickness.Left + _bodyCard.BorderThickness.Right
            + _body.Margin.Left + _body.Margin.Right;
        _body.Measure(new Windows.Foundation.Size(Math.Max(80, maxInner - bodyCardPadding), double.PositiveInfinity));
        double bodyWidth = _body.DesiredSize.Width + bodyCardPadding;

        double actionsWidth = 0;
        if (_actions.Visibility == Visibility.Visible)
        {
            _actions.Measure(new Windows.Foundation.Size(maxInner, double.PositiveInfinity));
            actionsWidth = _actions.DesiredSize.Width;
        }

        double needed = Math.Max(headerWidth, Math.Max(bodyWidth, actionsWidth)) + HorizontalPadding + 4;
        return Math.Clamp((int)Math.Ceiling(needed), MinCardWidth, MaxCardWidth);
    }

    // 测量当前内容所需的逻辑宽高并放到选区附近。
    private void _placeWithFittedSize(Point anchor)
    {
        int width = _measureTargetWidth();
        _lastWidth = width;
        _root.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
        int measured = (int)Math.Ceiling(_root.DesiredSize.Height) + 2;
        int desiredHeight = Math.Clamp(measured, MinCardHeight, MaxCardHeight);
        _lastHeight = desiredHeight;

        WindowPlacement._fit(this, anchor, width, desiredHeight, minimumHeight: 48, centered: false,
            ref _clientHeightOffset, ref _clientHeightDpi, _lastSelectionBounds);
    }

    // 首次渲染控件模板后，在尺寸偏差时微调一次。
    private void _fitAfterFirstLoad()
    {
        if (_hasLoadedOnce)
        {
            return;
        }
        _hasLoadedOnce = true;
        _root.XamlRoot.Changed += (_, _) => _syncDragRegion();
        _syncDragRegion();
        if (!IsVisible)
        {
            return;
        }
        _root.Measure(new Windows.Foundation.Size(_lastWidth, double.PositiveInfinity));
        int fitted = Math.Clamp((int)Math.Ceiling(_root.DesiredSize.Height) + 2, MinCardHeight, MaxCardHeight);
        double clientHeight = AppWindow.ClientSize.Height / (WindowPlacement._getDpi(Handle) / 96.0);
        if (Math.Abs(fitted - _lastHeight) >= 3 || Math.Abs(clientHeight - fitted) >= 3)
        {
            _placeWithFittedSize(_lastAnchor);
        }
    }

    // 只在浮窗所在桌面处理点外关闭，其他桌面的点击不影响本次结果。
    private void _dismissFromUi(bool keepManualCopy = false)
    {
        if (IsVisible)
        {
            _dismiss(keepManualCopy);
        }
    }

    // 收起本次查词，通知托盘清理请求及朗读状态。
    internal void _dismiss(bool keepManualCopy)
    {
        _hide();
        Dismissed?.Invoke(keepManualCopy);
    }
}
