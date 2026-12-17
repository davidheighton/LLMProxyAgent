using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;

namespace MTC;

/// <summary>
/// WebView2 can reject MoveFocus (E_INVALIDARG) when the host window is activated
/// while the controller is not ready. Avalonia raises that from the window procedure,
/// where it is unhandled and terminates MTC, so swallow it here and keep running.
/// </summary>
internal sealed class SafeNativeWebView : NativeWebView
{
    protected override Type StyleKeyOverride => typeof(NativeWebView);

    protected override void OnGotFocus(GotFocusEventArgs e)
    {
        try
        {
            base.OnGotFocus(e);
        }
        catch (Exception exception) when (exception is ArgumentException or COMException or InvalidOperationException)
        {
            TWXProxy.Core.GlobalModules.DebugLog($"[Dashboard] ignored WebView2 focus failure: {exception.Message}\n");
        }
    }
}
