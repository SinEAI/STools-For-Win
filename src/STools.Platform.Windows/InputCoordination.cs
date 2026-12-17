using STools.Contracts;

namespace STools.Platform.Windows;

/// <summary>Coordinates STools-owned pointer gestures via HostHub (retaining static fallback for standalone gesture unit tests).</summary>
public static class InputCoordination
{
    private static ISharedState _hub = new HostHub();

    public static void AttachHub(ISharedState hub) => _hub = hub;

    public static nint TouchpadMarker => _hub.TouchpadInjectionMarker;

    public static bool TouchpadDragging => _hub.PointerGestureActive;

    public static void SetTouchpadDragging(bool value) => _hub.SetPointerGestureActive(value);
}
