using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml.Controls;
using NvidiaGsyncTweaks.Model;
using static Microsoft.UI.Reactor.Factories;

namespace NvidiaGsyncTweaks.UI;

/// <summary>Companion of the "VRR maximum refresh cap" row: gives the desktop its full refresh rate back after a game.</summary>
internal static class CapReleaseCard
{
    public static Element Build(Ctx c) =>
        VStack(8,
            Ui.SectionHeader("Full refresh rate after games"),
            c.ReleaseResult is { } r
                ? InfoBar(r.Ok ? "Full refresh rate" : "Not released", r.Message)
                    .Severity(r.Ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning).IsClosable(false)
                : null,
            Ui.SettingCard("Release the cap when a game closes",
                "The driver can keep the desktop at the VRR maximum refresh cap after a game. When that happens, the display mode is programmed again " +
                "(the screen goes black for a moment). Runs in the background and starts with Windows. Only acts right after a game has closed, never while one is running.  " +
                "Takes effect immediately, no driver restart.",
                HStack(12,
                    Button("Release now", c.ReleaseCapNow).IsEnabled(!c.Busy && c.Stored(Catalog.MaxRefreshCap) is > 0),
                    ToggleSwitch(c.ReleaseCap, c.SetReleaseCap, onContent: "On", offContent: "Off")
                        .AutomationName("Release the cap when a game closes"))));
}
