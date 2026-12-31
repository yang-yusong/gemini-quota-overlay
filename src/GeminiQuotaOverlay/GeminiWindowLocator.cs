using System.Diagnostics;

namespace GeminiQuotaOverlay;

internal static class GeminiWindowLocator
{
    private const double MinMainWindowWidthDip = 400.0;
    private const double MinMainWindowHeightDip = 300.0;
    private const string TargetExeSuffix = @"\Gemini.exe";
    private const string OfficialPathMarker = @"\Google\Gemini\";

    public static bool IsGeminiProcessRunning()
    {
        Process[] procs;
        try
        {
            procs = Process.GetProcessesByName("Gemini");
        }
        catch
        {
            return false;
        }

        var found = false;
        foreach (var p in procs)
        {
            try
            {
                if (!found && !p.HasExited)
                {
                    var path = NativeMethods.TryGetProcessImagePath((uint)p.Id);
                    if (string.IsNullOrEmpty(path) ||
                        path.EndsWith(TargetExeSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                    }
                }
            }
            catch
            {
                // 进程可能刚退出，忽略单个异常
            }
            finally
            {
                p.Dispose();
            }
        }

        return found;
    }

    public static bool IsPrimaryCustomFrameWindow(IntPtr hwnd) =>
        !NativeMethods.HasSystemMenuStyle(hwnd);

    public static bool HasGeminiTitle(IntPtr hwnd) =>
        NativeMethods.TryGetWindowTitle(hwnd).Contains("Gemini", StringComparison.OrdinalIgnoreCase);

    public static IntPtr FindMainWindow()
    {
        var pidPathCache = new Dictionary<uint, string?>();
        var bestHwnd = IntPtr.Zero;
        var bestIsCustomFrame = false;
        var bestIsOfficial = false;
        var bestHasGeminiTitle = false;
        long bestArea = -1;

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!IsTargetDisplayable(hwnd, out var rect))
            {
                return true;
            }

            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0)
            {
                return true;
            }

            if (!pidPathCache.TryGetValue(pid, out var imagePath))
            {
                imagePath = NativeMethods.TryGetProcessImagePath(pid);
                pidPathCache[pid] = imagePath;
            }

            if (string.IsNullOrEmpty(imagePath) ||
                !imagePath.EndsWith(TargetExeSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var isCustomFrame = IsPrimaryCustomFrameWindow(hwnd);
            var hasGeminiTitle = HasGeminiTitle(hwnd);
            if (!isCustomFrame && !hasGeminiTitle)
            {
                return true;
            }

            var isOfficial = imagePath.Contains(OfficialPathMarker, StringComparison.OrdinalIgnoreCase);
            var area = (long)rect.Width * rect.Height;

            if (IsBetterCandidate(
                isCustomFrame,
                isOfficial,
                hasGeminiTitle,
                area,
                bestHwnd,
                bestIsCustomFrame,
                bestIsOfficial,
                bestHasGeminiTitle,
                bestArea))
            {
                bestHwnd = hwnd;
                bestIsCustomFrame = isCustomFrame;
                bestIsOfficial = isOfficial;
                bestHasGeminiTitle = hasGeminiTitle;
                bestArea = area;
            }

            return true;
        }, IntPtr.Zero);

        return bestHwnd;
    }

    public static bool IsValidTargetWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero ||
            !NativeMethods.IsWindow(hwnd) ||
            NativeMethods.IsOwnedOrDialogWindow(hwnd))
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var path = NativeMethods.TryGetProcessImagePath(pid);
        if (string.IsNullOrEmpty(path) ||
            !path.EndsWith(TargetExeSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (NativeMethods.HasSystemMenuStyle(hwnd) && !HasGeminiTitle(hwnd))
        {
            return false;
        }

        return true;
    }

    public static bool CanForegroundWindowTakeOver(IntPtr candidateHwnd, IntPtr currentTargetHwnd)
    {
        if (candidateHwnd == IntPtr.Zero ||
            !IsValidTargetWindow(candidateHwnd) ||
            !IsTargetDisplayable(candidateHwnd, out _))
        {
            return false;
        }

        if (currentTargetHwnd != IntPtr.Zero &&
            IsValidTargetWindow(currentTargetHwnd) &&
            IsTargetDisplayable(currentTargetHwnd, out _) &&
            IsPrimaryCustomFrameWindow(currentTargetHwnd) &&
            !IsPrimaryCustomFrameWindow(candidateHwnd))
        {
            return false;
        }

        return true;
    }

    private static bool IsBetterCandidate(
        bool isCustomFrame,
        bool isOfficial,
        bool hasGeminiTitle,
        long area,
        IntPtr bestHwnd,
        bool bestIsCustomFrame,
        bool bestIsOfficial,
        bool bestHasGeminiTitle,
        long bestArea)
    {
        if (bestHwnd == IntPtr.Zero)
        {
            return true;
        }

        if (isCustomFrame != bestIsCustomFrame)
        {
            return isCustomFrame;
        }

        if (isOfficial != bestIsOfficial)
        {
            return isOfficial;
        }

        if (hasGeminiTitle != bestHasGeminiTitle)
        {
            return hasGeminiTitle;
        }

        return area > bestArea;
    }

    public static bool IsTargetDisplayable(IntPtr hwnd, out NativeMethods.RECT bounds)
    {
        bounds = default;

        if (hwnd == IntPtr.Zero ||
            !NativeMethods.IsWindow(hwnd) ||
            NativeMethods.IsOwnedOrDialogWindow(hwnd))
        {
            return false;
        }

        if (!NativeMethods.IsWindowVisible(hwnd) ||
            NativeMethods.IsIconic(hwnd) ||
            NativeMethods.IsWindowCloaked(hwnd))
        {
            return false;
        }

        if (!NativeMethods.TryGetVisibleFrameBounds(hwnd, out bounds))
        {
            return false;
        }

        return MeetsMinimumMainWindowSize(hwnd, bounds);
    }

    private static bool MeetsMinimumMainWindowSize(IntPtr hwnd, NativeMethods.RECT bounds)
    {
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var minWidthPx = (int)Math.Round(MinMainWindowWidthDip * scale);
        var minHeightPx = (int)Math.Round(MinMainWindowHeightDip * scale);
        return bounds.Width >= minWidthPx && bounds.Height >= minHeightPx;
    }
}
