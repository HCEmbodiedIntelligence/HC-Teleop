using System;
using HcTeleop.HandTracking;
using UnityEngine;
using UnityEngine.XR;

public partial class UdpPoseSender
{
    private readonly TeleopModeGate modeGate = new TeleopModeGate(TeleopInputMode.Controller);
    private HandJointUdpSender handJointSender;
    private HandRayUiInteractor handRayInteractor;

    public TeleopInputMode CurrentInputMode => modeGate.CurrentMode;
    public bool IsHandMode => modeGate.IsHandMode;
    public bool IsControllerMode => modeGate.IsControllerMode;
    public bool LeftHandTracked => handJointSender != null && handJointSender.LeftHandTracked;
    public bool RightHandTracked => handJointSender != null && handJointSender.RightHandTracked;
    public bool IsHandArmFollowEnabled => handJointSender != null && handJointSender.IsArmFollowEnabled;
    public bool IsHandArmFollowArmed => handJointSender != null && handJointSender.IsArmFollowFistArmed;
    public bool IsHandHomeHolding => handJointSender != null && handJointSender.IsHomeGestureHolding;
    public float HandHomeHoldProgress => handJointSender != null ? handJointSender.HomeGestureProgress : 0f;
    public bool IsHandHomeRecentlyTriggered => handJointSender != null && (Time.realtimeSinceStartupAsDouble - handJointSender.LastHomeTriggeredTime) < 2.0;
    public int HandTrackingPort => handJointSender != null ? handJointSender.Port : HandJointUdpPacket.DefaultPort;

    public event Action<TeleopInputMode> InputModeChanged;

    private void InitializeHandModeComponents()
    {
        handJointSender = GetComponent<HandJointUdpSender>();
        if (handJointSender == null)
            handJointSender = gameObject.AddComponent<HandJointUdpSender>();

        Transform trackingSpace = referenceFrame != null
            ? referenceFrame
            : (head != null ? head.parent : null);
        handJointSender.Configure(referenceFrame, trackingSpace);
        handJointSender.SetHandVisualsActive(false);
        handJointSender.ArmFollowStateChanged -= OnHandArmFollowChanged;
        handJointSender.ArmFollowStateChanged += OnHandArmFollowChanged;
        handJointSender.RobotHomeTriggered -= OnHandRobotHomeTriggered;
        handJointSender.RobotHomeTriggered += OnHandRobotHomeTriggered;

        handRayInteractor = GetComponent<HandRayUiInteractor>();
        if (handRayInteractor == null)
            handRayInteractor = gameObject.AddComponent<HandRayUiInteractor>();
    }

    private void OnHandArmFollowChanged(bool _)
    {
        NetworkStatusChanged?.Invoke();
    }

    private void OnHandRobotHomeTriggered()
    {
        NetworkStatusChanged?.Invoke();
    }

    public void ToggleInputMode()
    {
        SetInputMode(IsHandMode ? TeleopInputMode.Controller : TeleopInputMode.HandTracking);
    }

    public void SetInputMode(TeleopInputMode targetMode)
    {
        if (targetMode == modeGate.CurrentMode)
            return;

        if (transmissionEnabled)
            SetTransmissionEnabled(false);

        modeGate.TrySwitchMode(targetMode, false, out _);
        ResetInputHistory();
        UpdateDiagnosticTrackingFlags();

        if (handJointSender != null)
        {
            if (IsHandMode)
                handJointSender.EnsureHandTrackingPermission();
            handJointSender.SetHandVisualsActive(IsHandMode);
        }

        if (handRayInteractor != null && !IsHandMode)
            handRayInteractor.Tick(handJointSender, false, false);

        Debug.Log(IsHandMode
            ? "[Teleop] 切换至手势追踪模式 (26关节 UDP 端口 " + HandTrackingPort + ")"
            : "[Teleop] 切换至手柄遥操作模式 (UDP " + (HasReceiver ? ReceiverAddress : "5005") + ")");

        InputModeChanged?.Invoke(modeGate.CurrentMode);
        NetworkStatusChanged?.Invoke();
    }

    private void UpdateDiagnosticTrackingFlags()
    {
        headTracked = head != null && IsTracked(XRNode.Head);
        if (IsHandMode)
        {
            leftTracked = LeftHandTracked;
            rightTracked = RightHandTracked;
        }
        else
        {
            leftTracked = leftController != null && IsTracked(XRNode.LeftHand);
            rightTracked = rightController != null && IsTracked(XRNode.RightHand);
        }
    }

    private void SampleHeadPoseInReferenceFrame(out Vector3 position, out Quaternion rotation)
    {
        headTracked = head != null && IsTracked(XRNode.Head);
        PoseState pose = ReadPose(head);
        position = pose.position;
        rotation = pose.rotation;
    }

    private void TickHandModeFrame(double nowSeconds, bool sendActive)
    {
        if (handJointSender == null)
            return;

        SampleHeadPoseInReferenceFrame(out Vector3 headPos, out Quaternion headRot);
        handJointSender.TickHandTracking(
            IsHandMode,
            sendActive,
            ReceiverIpAddress,
            sendRateHz,
            nowSeconds,
            headPos,
            headRot,
            IsEmergencyStopped);

        if (handRayInteractor != null)
        {
            handRayInteractor.Tick(
                handJointSender,
                IsHandMode,
                InterfaceVisibilityController.IsInterfaceVisible);
        }

        UpdateDiagnosticTrackingFlags();
    }

    private void SendHandModeStopPacket(double nowSeconds)
    {
        if (handJointSender == null)
            return;

        SampleHeadPoseInReferenceFrame(out Vector3 headPos, out Quaternion headRot);
        handJointSender.SendStopPackets(ReceiverIpAddress, nowSeconds, headPos, headRot);
    }
}
