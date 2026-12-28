using System.Runtime.InteropServices;
using NvidiaGsyncTweaks.Model;

namespace NvidiaGsyncTweaks.Native;

/// <summary>Reads the refresh rates of the primary display (used to pre-fill the LFC preview) and re-programs its mode.</summary>
internal static unsafe partial class DisplayModes
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DEVMODEW
    {
        public fixed char dmDeviceName[32];
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        public fixed char dmFormName[32];
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    private const uint ENUM_CURRENT_SETTINGS = 0xFFFFFFFF;

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplaySettingsW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumDisplaySettings(char* deviceName, uint modeNum, DEVMODEW* devMode);

    private const uint CDS_TEST = 0x2;
    private const uint CDS_FULLSCREEN = 0x4;       // temporary: never saved, Windows undoes it when this process ends
    private const uint DM_BITSPERPEL = 0x40000, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000;

    [LibraryImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW")]
    private static partial int ChangeDisplaySettingsEx(char* deviceName, DEVMODEW* devMode, nint hwnd, uint flags, void* param);

    // Display configuration API, structures as uint arrays: DISPLAYCONFIG_PATH_INFO = 18, DISPLAYCONFIG_MODE_INFO = 16,
    // DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO = 8 (type, size, adapter LUID, target id, flags, encoding, bits per channel)
    private const uint QDC_ONLY_ACTIVE_PATHS = 2, MODE_INFO_SOURCE = 1, GET_ADVANCED_COLOR_INFO = 9, ADVANCED_COLOR_ENABLED = 2;
    private const int PathSize = 18, ModeSize = 16;

    [LibraryImport("user32.dll")] private static partial int GetDisplayConfigBufferSizes(uint flags, uint* paths, uint* modes);
    [LibraryImport("user32.dll")] private static partial int QueryDisplayConfig(uint flags, uint* pathCount, uint* paths, uint* modeCount, uint* modes, void* topology);
    [LibraryImport("user32.dll")] private static partial int DisplayConfigGetDeviceInfo(uint* packet);

    /// <summary>Is HDR (advanced color) on for the primary display? False when unknown.</summary>
    public static bool HdrOn()
    {
        uint pathCount, modeCount;
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &pathCount, &modeCount) != 0) return false;
        var paths = new uint[Math.Max(1, pathCount) * PathSize];
        var modes = new uint[Math.Max(1, modeCount) * ModeSize];
        fixed (uint* pPaths = paths, pModes = modes)
        {
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &pathCount, pPaths, &modeCount, pModes, null) != 0) return false;
            for (int m = 0; m < modeCount; m++)
            {
                uint* mode = pModes + m * ModeSize;                       // infoType, id, adapter LUID, width, height, format, x, y
                if (mode[0] != MODE_INFO_SOURCE || mode[7] != 0 || mode[8] != 0) continue;     // the primary display is at 0,0
                for (int p = 0; p < pathCount; p++)
                {
                    uint* path = pPaths + p * PathSize;                   // source: LUID, id, mode, status; target: LUID, id, ...
                    if (path[0] != mode[2] || path[1] != mode[3] || path[2] != mode[1]) continue;
                    uint* info = stackalloc uint[8];
                    info[0] = GET_ADVANCED_COLOR_INFO;
                    info[1] = 8 * sizeof(uint);
                    info[2] = path[5];
                    info[3] = path[6];
                    info[4] = path[7];
                    info[5] = info[6] = info[7] = 0;
                    return DisplayConfigGetDeviceInfo(info) == 0 && (info[5] & ADVANCED_COLOR_ENABLED) != 0;
                }
            }
        }
        return false;
    }

    private static bool TryCurrent(out DEVMODEW mode)
    {
        DEVMODEW m = default;
        m.dmSize = (ushort)sizeof(DEVMODEW);
        bool ok = EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, &m);
        mode = m;
        return ok;
    }

    /// <summary>Refresh rate and size of the current mode of the primary display.</summary>
    public static (int Hz, int Width, int Height)? Current() =>
        TryCurrent(out var m) ? ((int)m.dmDisplayFrequency, (int)m.dmPelsWidth, (int)m.dmPelsHeight) : null;

    /// <summary>
    /// Makes the driver program the primary display's timing again: switches to another refresh rate, waits, and goes back to the mode it
    /// started with. Setting the same mode again (CDS_RESET) is not enough to make the driver drop a padded vtotal.
    /// </summary>
    public static bool Reprogram(int pauseMs)
    {
        if (!TryCurrent(out var original)) return false;
        original.dmFields = DM_BITSPERPEL | DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        int hz = (int)original.dmDisplayFrequency;

        var rates = new HashSet<uint>();
        for (uint i = 0; i < 4096; i++)
        {
            DEVMODEW m = default;
            m.dmSize = (ushort)sizeof(DEVMODEW);
            if (!EnumDisplaySettings(null, i, &m)) break;
            if (m.dmPelsWidth == original.dmPelsWidth && m.dmPelsHeight == original.dmPelsHeight && m.dmBitsPerPel == original.dmBitsPerPel)
                rates.Add(m.dmDisplayFrequency);
        }
        var other = original;
        other.dmDisplayFrequency = CapRelease.OtherRate(original.dmDisplayFrequency, rates);
        if (other.dmDisplayFrequency == 0 || ChangeDisplaySettingsEx(null, &other, 0, CDS_TEST, null) != 0) return false;

        bool switched = false;
        try
        {
            switched = ChangeDisplaySettingsEx(null, &other, 0, CDS_FULLSCREEN, null) == 0;
            if (switched) Thread.Sleep(pauseMs);
        }
        finally
        {
            ChangeDisplaySettingsEx(null, null, 0, 0, null);   // back to the mode saved in Windows
            for (int i = 0; i < 3 && Current()?.Hz != hz; i++)
            {
                Thread.Sleep(700);
                if (Current()?.Hz != hz) ChangeDisplaySettingsEx(null, &original, 0, 0, null);
            }
        }
        Thread.Sleep(500);
        return switched && Current()?.Hz == hz;
    }

    /// <summary>Current and highest refresh rate (at the current resolution) of the primary display.</summary>
    public static (int CurrentHz, int MaxHz)? Primary()
    {
        DEVMODEW cur = default;
        cur.dmSize = (ushort)sizeof(DEVMODEW);
        if (!EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, &cur)) return null;
        uint w = cur.dmPelsWidth, h = cur.dmPelsHeight;
        int max = (int)cur.dmDisplayFrequency;

        for (uint i = 0; i < 4096; i++)
        {
            DEVMODEW m = default;
            m.dmSize = (ushort)sizeof(DEVMODEW);
            if (!EnumDisplaySettings(null, i, &m)) break;
            if (m.dmPelsWidth == w && m.dmPelsHeight == h && m.dmDisplayFrequency > max)
                max = (int)m.dmDisplayFrequency;
        }
        return ((int)cur.dmDisplayFrequency, max);
    }
}
