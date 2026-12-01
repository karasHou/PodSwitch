using PodSwitch.Core;

namespace PodSwitch.App.Platform;

// The switch coordinator runs in the background; only the tray thread owns NotifyIcon.
internal sealed class TrayNotifier(NotifyIcon tray, Control uiAnchor) : ISwitchFailureNotifier
{
    public void ShowFailure(string message)
    {
        if (!uiAnchor.IsHandleCreated) return;
        try
        {
            uiAnchor.BeginInvoke((Action)(() =>
            {
                if (uiAnchor.IsDisposed) return;
                tray.BalloonTipTitle = "PodSwitch · 耳机切换失败";
                tray.BalloonTipText = message;
                tray.ShowBalloonTip(5000);
            }));
        }
        catch (InvalidOperationException) when (!uiAnchor.IsHandleCreated || uiAnchor.IsDisposed)
        {
            // The tray was closed while a background switch was finishing.
        }
    }
}
