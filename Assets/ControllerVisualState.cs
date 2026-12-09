using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit;
#if ENABLE_PICO_XR_SDK
using ByteDance.PICO.XR;
#endif

public sealed class ControllerVisualState : MonoBehaviour
{
    private Transform leftController;
    private Transform rightController;
    private GameObject leftMarker;
    private GameObject rightMarker;
    private XRInteractorLineVisual leftRayVisual;
    private XRInteractorLineVisual rightRayVisual;
    private readonly List<GameObject> leftModelRoots = new List<GameObject>();
    private readonly List<GameObject> rightModelRoots = new List<GameObject>();

    private bool markersRequested = true;
    private bool applicationFocused = true;
    private bool applicationPaused;
    private bool systemButtonHeld;
    private bool markerShortcutArmed;
    private UdpPoseSender poseSender;

    public bool MarkersRequested => markersRequested;

    public void Configure(Transform left, Transform right)
    {
        leftController = left;
        rightController = right;
        CacheVisualObjects();
        ApplyVisualState();
    }

    public void SetMarkersVisible(bool visible)
    {
        markersRequested = visible;
        ApplyVisualState();
    }

    private void Awake()
    {
        applicationFocused = Application.isFocused;
    }

    private void Update()
    {
        if (leftController == null || rightController == null)
            TryConfigureFromPoseReader();
        if (poseSender == null)
            poseSender = FindObjectOfType<UdpPoseSender>(true);

        bool menuPressed = IsRightMenuButtonPressed();
        if (menuPressed)
        {
            systemButtonHeld = true;
            markerShortcutArmed = false;
            HideAllVisuals();
            return;
        }

        if (systemButtonHeld)
            systemButtonHeld = false;

        if (poseSender != null && poseSender.IsHandMode)
        {
            markerShortcutArmed = false;
            ApplyVisualState();
            return;
        }

        ProcessMarkerShortcut();
        ApplyVisualState();
    }

    private void OnApplicationFocus(bool hasFocus)
    {
        applicationFocused = hasFocus;
        markerShortcutArmed = false;
        if (!hasFocus)
            HideAllVisuals();
    }

    private void OnApplicationPause(bool pauseStatus)
    {
        applicationPaused = pauseStatus;
        markerShortcutArmed = false;
        if (pauseStatus)
            HideAllVisuals();
    }

    private void OnDisable()
    {
        markerShortcutArmed = false;
    }

    private void ProcessMarkerShortcut()
    {
        if (!applicationFocused || applicationPaused ||
            !TryReadMarkerShortcutButton(XRNode.LeftHand, out bool y) ||
            !TryReadMarkerShortcutButton(XRNode.RightHand, out bool b))
        {
            markerShortcutArmed = false;
            return;
        }

        if (!y && !b)
            markerShortcutArmed = true;

        if (markerShortcutArmed && y && b)
        {
            markerShortcutArmed = false;
            SetMarkersVisible(!MarkersRequested);
        }
    }

    private static bool TryReadMarkerShortcutButton(XRNode node, out bool pressed)
    {
        pressed = false;
        InputDevice device = InputDevices.GetDeviceAtXRNode(node);
        return XrInputUtility.IsTracked(device) &&
            device.TryGetFeatureValue(CommonUsages.secondaryButton, out pressed);
    }

    private void TryConfigureFromPoseReader()
    {
        ControllerPoseReader poseReader = FindObjectOfType<ControllerPoseReader>(true);
        if (poseReader != null)
            Configure(poseReader.leftController, poseReader.rightController);
    }

    private void CacheVisualObjects()
    {
        leftRayVisual = leftController != null
            ? leftController.GetComponent<XRInteractorLineVisual>()
            : null;
        rightRayVisual = rightController != null
            ? rightController.GetComponent<XRInteractorLineVisual>()
            : null;

        CacheControllerVisuals(
            leftController,
            out leftMarker,
            leftModelRoots);
        CacheControllerVisuals(
            rightController,
            out rightMarker,
            rightModelRoots);
    }

    private static void CacheControllerVisuals(
        Transform controller,
        out GameObject marker,
        List<GameObject> modelRoots)
    {
        marker = null;
        modelRoots.Clear();

        if (controller == null)
            return;

        for (int index = 0; index < controller.childCount; index++)
        {
            Transform child = controller.GetChild(index);
            bool isMarker =
                child.GetComponent<RuntimeAxesMarker>() != null ||
                child.name.IndexOf("Marker", System.StringComparison.OrdinalIgnoreCase) >= 0;

            if (isMarker)
                marker = child.gameObject;
            else
                modelRoots.Add(child.gameObject);
        }
    }

    private void ApplyVisualState()
    {
        bool applicationActive =
            applicationFocused &&
            !applicationPaused &&
            !systemButtonHeld;

        bool leftTracked = applicationActive && XrInputUtility.IsTracked(XRNode.LeftHand);
        bool rightTracked = applicationActive && XrInputUtility.IsTracked(XRNode.RightHand);
        bool interfaceVisible = InterfaceVisibilityController.IsInterfaceVisible;
        bool handMode = poseSender != null && poseSender.IsHandMode;

        if (handMode)
        {
            bool handDeviceActive = IsHandTrackingDeviceActive();
            bool leftControllerActive = !handDeviceActive && leftTracked && !poseSender.LeftHandTracked;
            bool rightControllerActive = !handDeviceActive && rightTracked && !poseSender.RightHandTracked;

            SetObjectsActive(leftModelRoots, leftControllerActive);
            SetObjectsActive(rightModelRoots, rightControllerActive);
            SetRayVisible(leftRayVisual, leftControllerActive && interfaceVisible);
            SetRayVisible(rightRayVisual, rightControllerActive && interfaceVisible);

            if (leftMarker != null)
                leftMarker.SetActive(false);
            if (rightMarker != null)
                rightMarker.SetActive(false);
            return;
        }

        SetObjectsActive(leftModelRoots, leftTracked);
        SetObjectsActive(rightModelRoots, rightTracked);
        SetRayVisible(leftRayVisual, leftTracked && interfaceVisible);
        SetRayVisible(rightRayVisual, rightTracked && interfaceVisible);

        if (leftMarker != null)
            leftMarker.SetActive(leftTracked && markersRequested && interfaceVisible);
        if (rightMarker != null)
            rightMarker.SetActive(rightTracked && markersRequested && interfaceVisible);
    }

    private void HideAllVisuals()
    {
        SetObjectsActive(leftModelRoots, false);
        SetObjectsActive(rightModelRoots, false);
        SetRayVisible(leftRayVisual, false);
        SetRayVisible(rightRayVisual, false);

        if (leftMarker != null)
            leftMarker.SetActive(false);
        if (rightMarker != null)
            rightMarker.SetActive(false);
    }

    private static void SetObjectsActive(List<GameObject> objects, bool active)
    {
        foreach (GameObject item in objects)
        {
            if (item != null && item.activeSelf != active)
                item.SetActive(active);
        }
    }

    private static void SetRayVisible(
        XRInteractorLineVisual rayVisual,
        bool visible)
    {
        if (rayVisual != null && rayVisual.enabled != visible)
            rayVisual.enabled = visible;
    }

    private static bool IsHandTrackingDeviceActive()
    {
#if ENABLE_PICO_XR_SDK
        return PXR_HandTracking.GetActiveInputDevice() == ActiveInputDevice.HandTrackingActive;
#else
        return false;
#endif
    }

    private static bool IsRightMenuButtonPressed()
    {
        InputDevice device = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
        return device.isValid &&
               device.TryGetFeatureValue(CommonUsages.menuButton, out bool pressed) &&
               pressed;
    }
}
