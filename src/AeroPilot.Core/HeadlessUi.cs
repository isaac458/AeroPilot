namespace AeroPilot.Core;

/// <summary>v49: headless runs show no capsule/white-square window;
/// the gliding pointer stays visible so the user sees actions.</summary>
public static class HeadlessUi
{
    public static bool ShowCapsule(bool headless) => !headless;
    public static bool ShowPointer(bool headless) => true;
    public static bool CreateWebView(bool headless) => !headless;
}
