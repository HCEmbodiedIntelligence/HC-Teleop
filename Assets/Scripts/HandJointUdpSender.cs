using System;
using System.Net;
using System.Net.Sockets;
using UnityEngine;
#if ENABLE_PICO_XR_SDK
using ByteDance.PICO.XR;
#endif
#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine.Android;
#endif

namespace HcTeleop.HandTracking
{
    /// <summary>
    /// Samples PICO 26-joint hand tracking poses in Hand Mode and transmits separate
    /// 806-byte PICH v1 UDP packets for left and right hands on port 5008.
    /// </summary>
    public class HandJointUdpSender : MonoBehaviour
    {
        private const string HandTrackingPermission = "com.picovr.permission.HAND_TRACKING";

        [Header("Hand UDP Settings")]
        [SerializeField] private int port = HandJointUdpPacket.DefaultPort;
        [SerializeField] private bool enableFilter = true;
        [SerializeField] private double trackingGraceSeconds = 0.12;
        [SerializeField] private bool useSkeletonVisualizer = true;
        [SerializeField] private bool spawnSdkHandVisuals = false;

        private Transform referenceFrame;
        private Transform trackingSpace;

        private UdpClient udpClient;
        private IPEndPoint cachedEndPoint;
        private string cachedEndPointIp;
        private int cachedEndPointPort;

        private readonly byte[] sendBuffer = new byte[HandJointUdpPacket.PacketSize];
        private readonly HandJointPoseData[] rawJointScratch = new HandJointPoseData[HandJointUdpPacket.JointCount];
        private HandFrameData leftFrame = HandFrameData.CreateDefault(HandSide.Left);
        private HandFrameData rightFrame = HandFrameData.CreateDefault(HandSide.Right);
        private HandSkeletonFilter leftFilter;
        private HandSkeletonFilter rightFilter;
        private readonly PinchHysteresisFilter leftPinchFilter = new PinchHysteresisFilter();
        private readonly PinchHysteresisFilter rightPinchFilter = new PinchHysteresisFilter();
        private readonly DorsalFistFollowGesture armFollowGesture = new DorsalFistFollowGesture();
        private readonly PalmsTogetherHomeGesture homeGesture = new PalmsTogetherHomeGesture();
        private HandSkeletonVisualizer skeletonVisualizer;
        private AudioSource feedbackAudioSource;
        private AudioClip armedToneClip;
        private AudioClip followOnToneClip;
        private AudioClip followOffToneClip;
        private AudioClip homeTriggeredToneClip;
        private double lastHomeTriggeredTime = double.NegativeInfinity;

        private double nextSendTime;
        private double rateWindowStartTime;
        private int packetsInRateWindow;
        private float permissionRetryTimer;

        private GameObject leftHandVisualRoot;
        private GameObject rightHandVisualRoot;
        private bool visualsInitialized;
        private bool prevLeftTrackedLogged;
        private bool prevRightTrackedLogged;
        private bool prevHomeHoldingLogged;

#if ENABLE_PICO_XR_SDK
        private HandJointLocations sdkJointBuffer = new HandJointLocations
        {
            jointLocations = new HandJointLocation[(int)HandJoint.JointMax]
        };
        private HandAimState sdkAimBuffer;
#endif

        public int Port => port;
        public bool LeftHandTracked { get; private set; }
        public bool RightHandTracked { get; private set; }
        public bool LeftAimValid { get; private set; }
        public bool RightAimValid { get; private set; }
        public bool LeftPinching { get; private set; }
        public bool RightPinching { get; private set; }
        public float LeftPinchStrength { get; private set; }
        public float RightPinchStrength { get; private set; }
        public bool LeftInGraceHold { get; private set; }
        public bool RightInGraceHold { get; private set; }
        public bool IsArmFollowEnabled => armFollowGesture.IsArmFollowEnabled;
        public bool IsArmFollowFistArmed => armFollowGesture.BothFistArmed;
        public bool AreBothHandsDorsalUp => armFollowGesture.BothDorsalUp;
        public bool IsHomeGestureHolding => homeGesture.IsHolding;
        public float HomeGestureProgress => homeGesture.HoldProgress;
        public double LastHomeTriggeredTime => lastHomeTriggeredTime;
        public event Action<bool> ArmFollowStateChanged;
        public event Action RobotHomeTriggered;
        public Ray LeftAimRayWorld { get; private set; }
        public Ray RightAimRayWorld { get; private set; }
        public uint LeftSequence { get; private set; }
        public uint RightSequence { get; private set; }
        public float CurrentSendRateHz { get; private set; }

        public void Configure(Transform targetReferenceFrame, Transform targetTrackingSpace)
        {
            referenceFrame = targetReferenceFrame;
            trackingSpace = targetTrackingSpace != null ? targetTrackingSpace : targetReferenceFrame;
        }

        public void EnsureHandTrackingPermission()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!Permission.HasUserAuthorizedPermission(HandTrackingPermission))
            {
                Permission.RequestUserPermission(HandTrackingPermission);
            }
#endif
        }

        public void TickHandTracking(
            bool activeMode,
            bool transmissionEnabled,
            string receiverIp,
            float sendRateHz,
            double nowSeconds,
            Vector3 headPosition,
            Quaternion headRotation,
            bool isEmergencyStopped = false)
        {
            if (!activeMode)
            {
                bool wasFollowing = IsArmFollowEnabled;
                armFollowGesture.Reset(false);
                homeGesture.Reset();
                lastHomeTriggeredTime = double.NegativeInfinity;
                if (wasFollowing)
                    ArmFollowStateChanged?.Invoke(false);

                ResetTrackingState();
                leftFilter?.Reset();
                rightFilter?.Reset();
                leftPinchFilter.Reset();
                rightPinchFilter.Reset();
                SetHandVisualsActive(false);
                if (skeletonVisualizer != null)
                    skeletonVisualizer.HideAll();
                CurrentSendRateHz = 0f;
                packetsInRateWindow = 0;
                rateWindowStartTime = nowSeconds;
                nextSendTime = 0.0;
                return;
            }

            EnsureFiltersInitialized();

#if UNITY_ANDROID && !UNITY_EDITOR
            permissionRetryTimer -= Time.unscaledDeltaTime;
            if (permissionRetryTimer <= 0f)
            {
                permissionRetryTimer = 5f;
                if (!Permission.HasUserAuthorizedPermission(HandTrackingPermission))
                    Permission.RequestUserPermission(HandTrackingPermission);
            }
#endif

            SampleHand(
                HandSide.Left, nowSeconds, headPosition, headRotation,
                leftFilter, leftPinchFilter, ref leftFrame,
                out bool leftVisTracked, out bool leftGrace, out float leftStrength, out bool leftPinch);
            SampleHand(
                HandSide.Right, nowSeconds, headPosition, headRotation,
                rightFilter, rightPinchFilter, ref rightFrame,
                out bool rightVisTracked, out bool rightGrace, out float rightStrength, out bool rightPinch);

            LeftHandTracked = leftVisTracked;
            RightHandTracked = rightVisTracked;
            LeftInGraceHold = leftGrace;
            RightInGraceHold = rightGrace;
            LeftPinchStrength = leftStrength;
            RightPinchStrength = rightStrength;
            LeftPinching = leftPinch;
            RightPinching = rightPinch;
            LeftAimValid = (leftFrame.flags & (byte)HandPacketFlags.AimValid) != 0;
            RightAimValid = (rightFrame.flags & (byte)HandPacketFlags.AimValid) != 0;

            if (LeftHandTracked && !prevLeftTrackedLogged)
                Debug.Log($"[HandJointUdpSender] Left hand tracked (scale={leftFrame.handScale:F3})");
            if (RightHandTracked && !prevRightTrackedLogged)
                Debug.Log($"[HandJointUdpSender] Right hand tracked (scale={rightFrame.handScale:F3})");
            prevLeftTrackedLogged = LeftHandTracked;
            prevRightTrackedLogged = RightHandTracked;

            if (!transmissionEnabled || isEmergencyStopped)
            {
                bool wasFollowing = IsArmFollowEnabled;
                armFollowGesture.Reset(transmissionEnabled && isEmergencyStopped);
                homeGesture.Reset();
                prevHomeHoldingLogged = false;
                if (wasFollowing && !IsArmFollowEnabled)
                    ArmFollowStateChanged?.Invoke(false);
            }
            else
            {
                armFollowGesture.Update(
                    nowSeconds,
                    LeftHandTracked && !LeftInGraceHold,
                    in leftFrame,
                    RightHandTracked && !RightInGraceHold,
                    in rightFrame,
                    out bool armedJustEntered,
                    out bool toggled,
                    out bool nowFollowing);

                if (armedJustEntered)
                    PlayFollowFeedbackTone(0);

                if (toggled)
                {
                    PlayFollowFeedbackTone(nowFollowing ? 1 : 2);
                    Debug.Log(nowFollowing
                        ? "[HandJointUdpSender] 双手手背朝上握拳松开 -> 同步机械臂跟随已开启 (Virtual Right Grip HELD)"
                        : "[HandJointUdpSender] 双手手背朝上握拳松开 -> 机械臂跟随已停止 (Virtual Right Grip RELEASED)");
                    ArmFollowStateChanged?.Invoke(nowFollowing);
                }

                homeGesture.Update(
                    nowSeconds,
                    LeftHandTracked,
                    in leftFrame,
                    RightHandTracked,
                    in rightFrame,
                    out bool homeTriggered);

                if (homeGesture.IsHolding && !prevHomeHoldingLogged)
                    Debug.Log("[HandJointUdpSender] 检测到双手合掌，保持 0.65s 触发回零...");
                prevHomeHoldingLogged = homeGesture.IsHolding;

                if (homeTriggered)
                {
                    if (IsArmFollowEnabled)
                    {
                        armFollowGesture.Reset(emitReleaseIfFollowing: true);
                        ArmFollowStateChanged?.Invoke(false);
                    }
                    lastHomeTriggeredTime = nowSeconds;
                    PlayFollowFeedbackTone(3);
                    Debug.Log("[HandJointUdpSender] 双手合掌保持 -> 触发机器人回零 (RobotHomeTriggered)");
                    RobotHomeTriggered?.Invoke();
                }
            }

            if (useSkeletonVisualizer)
            {
                EnsureSkeletonVisualizer();
                if (skeletonVisualizer != null)
                {
                    skeletonVisualizer.UpdateHand(HandSide.Left, LeftHandTracked, LeftPinching, LeftInGraceHold, referenceFrame, in leftFrame, IsArmFollowEnabled, IsArmFollowFistArmed, HomeGestureProgress);
                    skeletonVisualizer.UpdateHand(HandSide.Right, RightHandTracked, RightPinching, RightInGraceHold, referenceFrame, in rightFrame, IsArmFollowEnabled, IsArmFollowFistArmed, HomeGestureProgress);
                }
            }
            else if (skeletonVisualizer != null)
            {
                skeletonVisualizer.HideAll();
            }

            SetHandVisualsActive(true);

            if (!transmissionEnabled || string.IsNullOrEmpty(receiverIp) || sendRateHz <= 0f)
            {
                CurrentSendRateHz = 0f;
                packetsInRateWindow = 0;
                rateWindowStartTime = nowSeconds;
                nextSendTime = 0.0;
                return;
            }

            double interval = 1.0 / sendRateHz;
            if (nextSendTime <= 0.0)
            {
                nextSendTime = nowSeconds;
                rateWindowStartTime = nowSeconds;
                packetsInRateWindow = 0;
            }

            if (nowSeconds + 0.0005 < nextSendTime)
                return;

            nextSendTime += interval;
            if (nextSendTime < nowSeconds - interval)
                nextSendTime = nowSeconds + interval;

            LeftSequence++;
            RightSequence++;
            leftFrame.sequence = LeftSequence;
            rightFrame.sequence = RightSequence;

            byte ctrlFlags = (byte)(armFollowGesture.ConsumeControlFlags() | homeGesture.ConsumeControlFlags());
            leftFrame.controlFlags = ctrlFlags;
            rightFrame.controlFlags = ctrlFlags;

            bool sentLeft = SendFrame(receiverIp, in leftFrame);
            bool sentRight = SendFrame(receiverIp, in rightFrame);
            if (sentLeft)
                packetsInRateWindow++;
            if (sentRight)
                packetsInRateWindow++;

            double elapsed = nowSeconds - rateWindowStartTime;
            if (elapsed >= 0.5)
            {
                // Report frame-pair rate (Hz) to match controller SendRateHz convention.
                CurrentSendRateHz = (float)((packetsInRateWindow * 0.5) / elapsed);
                packetsInRateWindow = 0;
                rateWindowStartTime = nowSeconds;
            }
        }

        public void SendStopPackets(string receiverIp, double nowSeconds, Vector3 headPosition, Quaternion headRotation)
        {
            bool wasFollowing = IsArmFollowEnabled;
            armFollowGesture.Reset(emitReleaseIfFollowing: true);
            homeGesture.Reset();
            byte stopCtrlFlags = armFollowGesture.ConsumeControlFlags();

            if (!string.IsNullOrEmpty(receiverIp))
            {
                LeftSequence++;
                RightSequence++;

                PrepareStopFrame(HandSide.Left, LeftSequence, nowSeconds, stopCtrlFlags, headPosition, headRotation, ref leftFrame);
                PrepareStopFrame(HandSide.Right, RightSequence, nowSeconds, stopCtrlFlags, headPosition, headRotation, ref rightFrame);

                SendFrame(receiverIp, in leftFrame);
                SendFrame(receiverIp, in rightFrame);
            }

            if (wasFollowing)
                ArmFollowStateChanged?.Invoke(false);

            CurrentSendRateHz = 0f;
            packetsInRateWindow = 0;
            nextSendTime = 0.0;
        }

        private void PlayFollowFeedbackTone(int kind)
        {
            if (!Application.isPlaying)
                return;

            try
            {
                if (feedbackAudioSource == null)
                {
                    feedbackAudioSource = GetComponent<AudioSource>();
                    if (feedbackAudioSource == null)
                        feedbackAudioSource = gameObject.AddComponent<AudioSource>();
                    feedbackAudioSource.playOnAwake = false;
                    feedbackAudioSource.spatialBlend = 0f;
                    feedbackAudioSource.volume = 0.35f;
                }

                AudioClip clip = null;
                if (kind == 0)
                {
                    if (armedToneClip == null)
                        armedToneClip = CreateToneClip("ArmFollowArmedTone", 660f, 660f, 0.05f);
                    clip = armedToneClip;
                }
                else if (kind == 1)
                {
                    if (followOnToneClip == null)
                        followOnToneClip = CreateToneClip("ArmFollowOnTone", 587f, 880f, 0.14f);
                    clip = followOnToneClip;
                }
                else if (kind == 2)
                {
                    if (followOffToneClip == null)
                        followOffToneClip = CreateToneClip("ArmFollowOffTone", 784f, 440f, 0.14f);
                    clip = followOffToneClip;
                }
                else
                {
                    if (homeTriggeredToneClip == null)
                        homeTriggeredToneClip = CreateToneClip("RobotHomeTriggeredTone", 523f, 1046f, 0.22f);
                    clip = homeTriggeredToneClip;
                }

                if (clip != null)
                    feedbackAudioSource.PlayOneShot(clip);
            }
            catch
            {
                // Ignore audio playback issues when audio device is unavailable.
            }
        }

        private static AudioClip CreateToneClip(string name, float freqStartHz, float freqEndHz, float durationSec)
        {
            const int sampleRate = 24000;
            int samples = Math.Max(64, (int)(sampleRate * durationSec));
            float[] data = new float[samples];
            double phase = 0.0;
            for (int i = 0; i < samples; i++)
            {
                float t = (float)i / samples;
                float freq = Mathf.Lerp(freqStartHz, freqEndHz, t);
                phase += (2.0 * Math.PI * freq) / sampleRate;
                float env = Mathf.Sin(t * Mathf.PI);
                data[i] = (float)Math.Sin(phase) * env * 0.5f;
            }

            AudioClip clip = AudioClip.Create(name, samples, 1, sampleRate, false);
            clip.SetData(data, 0);
            return clip;
        }

        public void SetHandVisualsActive(bool active)
        {
            bool showSdkMeshes = active && spawnSdkHandVisuals;
            if (showSdkMeshes && !visualsInitialized)
                InitializeSdkHandVisuals();

            if (leftHandVisualRoot != null)
                leftHandVisualRoot.SetActive(showSdkMeshes && LeftHandTracked);
            if (rightHandVisualRoot != null)
                rightHandVisualRoot.SetActive(showSdkMeshes && RightHandTracked);

            if (!active && skeletonVisualizer != null)
                skeletonVisualizer.HideAll();
        }

        private void EnsureFiltersInitialized()
        {
            if (leftFilter == null)
                leftFilter = new HandSkeletonFilter(trackingGraceSeconds);
            if (rightFilter == null)
                rightFilter = new HandSkeletonFilter(trackingGraceSeconds);
        }

        private void EnsureSkeletonVisualizer()
        {
            if (skeletonVisualizer == null)
                skeletonVisualizer = GetComponent<HandSkeletonVisualizer>();
            if (skeletonVisualizer == null)
                skeletonVisualizer = gameObject.AddComponent<HandSkeletonVisualizer>();
        }

        private void ResetTrackingState()
        {
            LeftHandTracked = false;
            RightHandTracked = false;
            LeftInGraceHold = false;
            RightInGraceHold = false;
            LeftAimValid = false;
            RightAimValid = false;
            LeftPinching = false;
            RightPinching = false;
            LeftPinchStrength = 0f;
            RightPinchStrength = 0f;
            LeftAimRayWorld = default;
            RightAimRayWorld = default;
            prevLeftTrackedLogged = false;
            prevRightTrackedLogged = false;
            prevHomeHoldingLogged = false;
        }

        private void PrepareStopFrame(
            HandSide side,
            uint seq,
            double nowSeconds,
            byte controlFlags,
            Vector3 headPosition,
            Quaternion headRotation,
            ref HandFrameData frame)
        {
            frame.handSide = (byte)side;
            frame.sequence = seq;
            frame.timestamp = nowSeconds;
            frame.flags = (byte)HandPacketFlags.StopPacket;
            frame.controlFlags = controlFlags;
            frame.handScale = 1f;
            frame.jointCount = HandJointUdpPacket.JointCount;
            WriteHeadPose(headPosition, headRotation, ref frame);

            for (int i = 0; i < frame.joints.Length; i++)
                frame.joints[i] = HandJointPoseData.Identity;
        }

        private void SampleHand(
            HandSide side,
            double nowSeconds,
            Vector3 headPosition,
            Quaternion headRotation,
            HandSkeletonFilter skelFilter,
            PinchHysteresisFilter pinchFilter,
            ref HandFrameData frame,
            out bool visualTracked,
            out bool inGraceHold,
            out float pinchStrength,
            out bool stablePinching)
        {
            frame.handSide = (byte)side;
            frame.timestamp = nowSeconds;
            frame.jointCount = HandJointUdpPacket.JointCount;
            WriteHeadPose(headPosition, headRotation, ref frame);

            byte rawFlags = 0;
            float rawScale = 1f;
            bool gotJoints = false;
            float touchStrength = 0f;
            bool sdkPinchFlag = false;

#if ENABLE_PICO_XR_SDK
            HandType pxrSide = side == HandSide.Left ? HandType.HandLeft : HandType.HandRight;
            if (sdkJointBuffer.jointLocations == null || sdkJointBuffer.jointLocations.Length != (int)HandJoint.JointMax)
                sdkJointBuffer.jointLocations = new HandJointLocation[(int)HandJoint.JointMax];

            gotJoints = PXR_HandTracking.GetJointLocations(pxrSide, ref sdkJointBuffer)
                && sdkJointBuffer.isActive != 0
                && sdkJointBuffer.jointLocations != null;

            if (gotJoints)
            {
                rawFlags |= (byte)HandPacketFlags.Tracked;
                if (sdkJointBuffer.handScale > 0.01f)
                    rawScale = sdkJointBuffer.handScale;
                else if (PXR_HandTracking.GetHandScale(pxrSide, ref rawScale) && rawScale <= 0.01f)
                    rawScale = 1f;

                int copyCount = Math.Min((int)HandJoint.JointMax, sdkJointBuffer.jointLocations.Length);
                for (int i = 0; i < copyCount; i++)
                {
                    HandJointLocation src = sdkJointBuffer.jointLocations[i];
                    Vector3 rawPos = src.pose.Position.ToVector3();
                    Quaternion rawRot = src.pose.Orientation.ToQuat();
                    ConvertTrackingToReferenceFrame(rawPos, rawRot, out Vector3 refPos, out Quaternion refRot);

                    rawJointScratch[i] = new HandJointPoseData
                    {
                        statusFlags = (byte)((ulong)src.locationStatus & 0x0Fu),
                        px = refPos.x,
                        py = refPos.y,
                        pz = refPos.z,
                        rx = refRot.x,
                        ry = refRot.y,
                        rz = refRot.z,
                        rw = refRot.w
                    };
                }
            }
            else
            {
                for (int i = 0; i < rawJointScratch.Length; i++)
                    rawJointScratch[i] = HandJointPoseData.Identity;
            }

            if (gotJoints && PXR_HandTracking.GetAimState(pxrSide, ref sdkAimBuffer))
            {
                HandAimStatus aim = sdkAimBuffer.aimStatus;
                touchStrength = sdkAimBuffer.touchStrengthRay;
                if ((aim & HandAimStatus.AimRayValid) != 0)
                {
                    rawFlags |= (byte)HandPacketFlags.AimValid;
                    Ray worldRay = ComputeAimRayWorld(sdkAimBuffer.aimRayPose.Position.ToVector3(), sdkAimBuffer.aimRayPose.Orientation.ToQuat());
                    if (side == HandSide.Left) LeftAimRayWorld = worldRay;
                    else RightAimRayWorld = worldRay;
                }
                else
                {
                    if (side == HandSide.Left) LeftAimRayWorld = default;
                    else RightAimRayWorld = default;
                }

                if ((aim & HandAimStatus.AimIndexPinching) != 0)
                {
                    rawFlags |= (byte)HandPacketFlags.IndexPinching;
                    sdkPinchFlag = true;
                }
                if ((aim & HandAimStatus.AimMiddlePinching) != 0) rawFlags |= (byte)HandPacketFlags.MiddlePinching;
                if ((aim & HandAimStatus.AimRingPinching) != 0) rawFlags |= (byte)HandPacketFlags.RingPinching;
                if ((aim & HandAimStatus.AimLittlePinching) != 0) rawFlags |= (byte)HandPacketFlags.LittlePinching;
                if ((aim & HandAimStatus.AimRayTouched) != 0)
                {
                    rawFlags |= (byte)HandPacketFlags.RayTouched;
                    sdkPinchFlag = true;
                }
            }
            else
            {
                if (side == HandSide.Left) LeftAimRayWorld = default;
                else RightAimRayWorld = default;
            }
#else
            for (int i = 0; i < rawJointScratch.Length; i++)
                rawJointScratch[i] = HandJointPoseData.Identity;
            if (side == HandSide.Left) LeftAimRayWorld = default;
            else RightAimRayWorld = default;
#endif

            if (enableFilter && skelFilter != null)
            {
                skelFilter.Update(
                    gotJoints,
                    nowSeconds,
                    rawScale,
                    rawFlags,
                    rawJointScratch,
                    ref frame,
                    out visualTracked,
                    out inGraceHold);
            }
            else
            {
                frame.flags = rawFlags;
                frame.handScale = rawScale;
                for (int i = 0; i < HandJointUdpPacket.JointCount; i++)
                    frame.joints[i] = gotJoints ? rawJointScratch[i] : HandJointPoseData.Identity;
                visualTracked = gotJoints;
                inGraceHold = false;
            }

            if (!visualTracked || inGraceHold)
            {
                pinchFilter?.Reset();
                pinchStrength = 0f;
                stablePinching = false;
                return;
            }

            pinchStrength = touchStrength;
            bool hasValidTips =
                (frame.joints[5].statusFlags & (byte)HandJointStatusFlags.PositionValid) != 0 &&
                (frame.joints[10].statusFlags & (byte)HandJointStatusFlags.PositionValid) != 0;
            float tipDistanceMeters = 1f;
            if (hasValidTips)
            {
                float dx = frame.joints[5].px - frame.joints[10].px;
                float dy = frame.joints[5].py - frame.joints[10].py;
                float dz = frame.joints[5].pz - frame.joints[10].pz;
                tipDistanceMeters = Mathf.Sqrt(dx * dx + dy * dy + dz * dz);
            }

            stablePinching = pinchFilter != null
                ? pinchFilter.Update(touchStrength, sdkPinchFlag, tipDistanceMeters, hasValidTips)
                : sdkPinchFlag;

            if (stablePinching)
                frame.flags |= (byte)HandPacketFlags.IndexPinching;
            else
                frame.flags &= (byte)~HandPacketFlags.IndexPinching;
        }

        private void ConvertTrackingToReferenceFrame(Vector3 rawPos, Quaternion rawRot, out Vector3 outPos, out Quaternion outRot)
        {
            if (referenceFrame == null || trackingSpace == null || referenceFrame == trackingSpace)
            {
                outPos = rawPos;
                outRot = rawRot;
                return;
            }

            Vector3 worldPos = trackingSpace.TransformPoint(rawPos);
            Quaternion worldRot = trackingSpace.rotation * rawRot;
            outPos = referenceFrame.InverseTransformPoint(worldPos);
            outRot = Quaternion.Inverse(referenceFrame.rotation) * worldRot;
        }

        private Ray ComputeAimRayWorld(Vector3 localPos, Quaternion localRot)
        {
            Transform space = trackingSpace != null ? trackingSpace : referenceFrame;
            if (space == null)
                return new Ray(localPos, localRot * Vector3.forward);

            Vector3 origin = space.TransformPoint(localPos);
            Vector3 direction = (space.rotation * localRot) * Vector3.forward;
            return new Ray(origin, direction);
        }

        private static void WriteHeadPose(Vector3 headPosition, Quaternion headRotation, ref HandFrameData frame)
        {
            frame.headPx = headPosition.x;
            frame.headPy = headPosition.y;
            frame.headPz = headPosition.z;
            frame.headRx = headRotation.x;
            frame.headRy = headRotation.y;
            frame.headRz = headRotation.z;
            frame.headRw = headRotation.w;
        }

        private bool SendFrame(string receiverIp, in HandFrameData frame)
        {
            if (string.IsNullOrEmpty(receiverIp))
                return false;

            if (udpClient == null)
            {
                try
                {
                    udpClient = new UdpClient();
                    udpClient.Client.Blocking = false;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[HandJointUdpSender] Failed to initialize UDP socket: " + ex.Message);
                    return false;
                }
            }

            if (cachedEndPoint == null || cachedEndPointIp != receiverIp || cachedEndPointPort != port)
            {
                if (!IPAddress.TryParse(receiverIp, out IPAddress address))
                    return false;

                cachedEndPoint = new IPEndPoint(address, port);
                cachedEndPointIp = receiverIp;
                cachedEndPointPort = port;
            }

            try
            {
                int size = HandJointUdpPacket.WritePacket(in frame, sendBuffer);
                udpClient.Send(sendBuffer, size, cachedEndPoint);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[HandJointUdpSender] UDP send error: " + ex.Message);
                return false;
            }
        }

        private void InitializeSdkHandVisuals()
        {
            visualsInitialized = true;
            Transform parent = trackingSpace != null ? trackingSpace : referenceFrame;
            leftHandVisualRoot = InstantiateHandPrefab("Prefabs/HandLeft", parent);
            rightHandVisualRoot = InstantiateHandPrefab("Prefabs/HandRight", parent);
            Debug.Log($"[HandJointUdpSender] Hand visuals initialized: left={(leftHandVisualRoot != null)}, right={(rightHandVisualRoot != null)}, parent={(parent != null ? parent.name : "null")}");
        }

        private static GameObject InstantiateHandPrefab(string resourcePath, Transform parent)
        {
            GameObject prefab = Resources.Load<GameObject>(resourcePath);
            if (prefab == null)
                return null;

            GameObject instance = Instantiate(prefab, parent);
            instance.name = prefab.name;
            instance.transform.localPosition = Vector3.zero;
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = Vector3.one;

            SuppressDefaultHandRayRenderers(instance);
#if ENABLE_PICO_XR_SDK
            PXR_VstModelPosCheck vstCheck = instance.GetComponent<PXR_VstModelPosCheck>();
            if (vstCheck == null)
                vstCheck = instance.AddComponent<PXR_VstModelPosCheck>();
            vstCheck.IsController = false;
#endif
            instance.SetActive(false);
            return instance;
        }

        private static void SuppressDefaultHandRayRenderers(GameObject handRoot)
        {
            if (handRoot == null)
                return;

            Transform rayRoot = handRoot.transform.Find("RayPose");
            Renderer[] renderers = handRoot.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null)
                    continue;

                bool isRayRenderer =
                    (rayRoot != null && (r.transform == rayRoot || r.transform.IsChildOf(rayRoot))) ||
                    r.name.IndexOf("Ray", StringComparison.OrdinalIgnoreCase) >= 0;

                if (isRayRenderer)
                {
                    r.enabled = false;
                }
                else
                {
                    r.enabled = true;
                    if (r is SkinnedMeshRenderer smr)
                        smr.updateWhenOffscreen = true;
                }
            }
        }

        private void OnDestroy()
        {
            if (udpClient != null)
            {
                try
                {
                    udpClient.Close();
                }
                catch
                {
                    // Ignore close errors during teardown.
                }
                udpClient = null;
            }

            if (leftHandVisualRoot != null)
                Destroy(leftHandVisualRoot);
            if (rightHandVisualRoot != null)
                Destroy(rightHandVisualRoot);
        }
    }
}
