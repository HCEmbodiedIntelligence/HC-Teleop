using UnityEngine.XR;

public static class XrInputUtility
{
    public const float DefaultGripThreshold = 0.55f;

    public static bool IsGripHeld(XRNode node, float threshold = DefaultGripThreshold)
    {
        InputDevice device = InputDevices.GetDeviceAtXRNode(node);
        if (!device.isValid)
            return false;

        if (device.TryGetFeatureValue(CommonUsages.gripButton, out bool pressed) && pressed)
            return true;

        return device.TryGetFeatureValue(CommonUsages.grip, out float value) && value >= threshold;
    }

    public static bool IsAnyGripHeld(float threshold = DefaultGripThreshold)
    {
        return IsGripHeld(XRNode.LeftHand, threshold) || IsGripHeld(XRNode.RightHand, threshold);
    }

    public static bool IsTracked(XRNode node, bool defaultWhenUnsupported = true)
    {
        return IsTracked(InputDevices.GetDeviceAtXRNode(node), defaultWhenUnsupported);
    }

    public static bool IsTracked(InputDevice device, bool defaultWhenUnsupported = true)
    {
        if (!device.isValid)
            return false;

        if (device.TryGetFeatureValue(CommonUsages.isTracked, out bool tracked))
            return tracked;

        if (device.TryGetFeatureValue(CommonUsages.trackingState, out InputTrackingState state))
            return (state & (InputTrackingState.Position | InputTrackingState.Rotation)) != 0;

        return defaultWhenUnsupported;
    }
}
