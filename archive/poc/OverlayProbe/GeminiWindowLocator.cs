namespace OverlayProbe;

internal static class GeminiWindowLocator
{
    private const int MinMainWindowWidthPx = 400;
    private const int MinMainWindowHeightPx = 300;
    private const string TargetExeSuffix = @"\Gemini.exe";
    private const string OfficialPathMarker = @"\Google\Gemini\";

    public static IntPtr FindMainWindow()
    {
        var pidPathCache = new Dictionary<uint, string?>();
        var bestHwnd = IntPtr.Zero;
        var bestIsOfficial = false;
        long bestArea = -1;

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
            {
                return true;
            }

            if (NativeMethods.IsIconic(hwnd) || NativeMethods.IsWindowCloaked(hwnd))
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

            if (!NativeMethods.TryGetVisibleFrameBounds(hwnd, out var rect))
            {
                return true;
            }

            if (rect.Width < MinMainWindowWidthPx || rect.Height < MinMainWindowHeightPx)
            {
                return true;
            }

            var isOfficial = imagePath.Contains(OfficialPathMarker, StringComparison.OrdinalIgnoreCase);
            var area = (long)rect.Width * rect.Height;

            if (bestHwnd == IntPtr.Zero ||
                (isOfficial && !bestIsOfficial) ||
                (isOfficial == bestIsOfficial && area > bestArea))
            {
                bestHwnd = hwnd;
                bestIsOfficial = isOfficial;
                bestArea = area;
            }

            return true;
        }, IntPtr.Zero);

        return bestHwnd;
    }

    public static bool IsValidTargetWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var path = NativeMethods.TryGetProcessImagePath(pid);
        return !string.IsNullOrEmpty(path) &&
               path.EndsWith(TargetExeSuffix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTargetDisplayable(IntPtr hwnd, out NativeMethods.RECT bounds)
    {
        bounds = default;

        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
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

        return bounds.Width >= MinMainWindowWidthPx && bounds.Height >= MinMainWindowHeightPx;
    }
}
