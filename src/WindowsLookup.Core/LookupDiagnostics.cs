using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace WindowsLookup;

internal enum LookupReason
{
    SourceChanged,
    EntryProtected,
    EntryUnverified,
    CaptureBusy,
    UiaProtected,
    UiaSelected,
    UiaSelectedRibbonRetained,
    UiaFocusUnverified,
    UiaWithoutSelection,
    ManualCopy,
    ClipboardTimeout,
    ClipboardFallback,
    ClipboardSnapshotRejected,
    ClipboardWindowMissing,
    TriggerKeysHeld,
    TerminalBlocked,
    StabilizeTimeout,
    StabilizeBlocked,
    RecheckMismatch,
    RecheckBlocked,
    AfterRecheckUnverified,
    AfterRecheckSelected,
    AfterRecheckResult,
    CopySendBlocked,
    CopySendRejected,
    CopyOk,
    CopyNoSelection,
    CopyReadRejected,
}

// 仅保存取词路径、窗口类名和焦点核验状态的本地诊断。
internal static class LookupDiagnostics
{
    internal const int MaxLogBytes = 256 * 1024;
    private static readonly object LogLock = new();
    private static readonly UTF8Encoding LogEncoding = new(false);
    private static readonly string LogDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TapGloss", "logs");

    // 从窗口句柄和 UIA 结果提取诊断字段，交给日志格式化与过滤。
    internal static void _record(LookupReason reason, CaptureStatus status, nint source, nint initialFocus,
        long startedAt, int dismissCount = 0, SelectionCapture? automationCapture = null)
    {
        bool hasFocus = WindowsHotkey._tryGetFocusState(source, out nint finalFocus, out bool inMenu);
        _write(LogDirectory, reason, status, SelectionReader._getWindowClass(source), SelectionReader._getWindowClass(initialFocus),
            hasFocus ? SelectionReader._getWindowClass(finalFocus) : "", hasFocus && inMenu, dismissCount,
            (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, automationCapture?.FocusedElementClass,
            automationCapture?.AutomationFocusChecked ?? false, automationCapture?.FocusMovedWithinWindow ?? false);
    }

    // 串行写入一条限定字段的记录，超过 256 KiB 前轮转并保留一份旧文件。
    internal static void _write(string directory, LookupReason reason, CaptureStatus status, string sourceClass,
        string initialFocusClass, string finalFocusClass, bool inMenu, int dismissCount, long elapsedMs,
        string? uiaClass = null, bool uiaChecked = false, bool uiaMoved = false)
    {
        string reasonCode = JsonNamingPolicy.KebabCaseLower.ConvertName(reason.ToString());
        string line = FormattableString.Invariant(
            $"{DateTimeOffset.UtcNow:O} status={status} reason={reasonCode} sourceClass={_classToken(sourceClass)} initialFocusClass={_classToken(initialFocusClass)} finalFocusClass={_classToken(finalFocusClass)} inMenu={inMenu} dismissCount={dismissCount} elapsedMs={elapsedMs} uiaClass={_classToken(uiaClass)} uiaChecked={uiaChecked} uiaMoved={uiaMoved}\r\n");
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "lookup.log");
                if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes - LogEncoding.GetByteCount(line))
                {
                    File.Move(path, path + ".old", overwrite: true);
                }
                File.AppendAllText(path, line, LogEncoding);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("取词诊断写入失败（{0}）。", reasonCode);
        }
    }

    // 类名只接受限定字符，拒绝空白、控制字符和可注入额外字段的值。
    private static string _classToken(string? name) =>
        name is { Length: > 0 and <= 128 } && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or ':' or '.' or '-' or '#')
            ? name : "-";
}
