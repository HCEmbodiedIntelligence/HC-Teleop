using System;

namespace HcTeleop.HandTracking
{
    /// <summary>
    /// Adaptive Casiez et al. One-Euro low-pass filter for scalar signals.
    /// Strong smoothing when stationary/slow; minimal lag during fast motion.
    /// Pure C# with no UnityEngine dependency.
    /// </summary>
    public sealed class OneEuroScalarFilter
    {
        private readonly float minCutoff;
        private readonly float beta;
        private readonly float dCutoff;

        private bool hasValue;
        private float lastValue;
        private float filteredDerivative;

        public bool HasValue => hasValue;
        public float LastValue => lastValue;

        public OneEuroScalarFilter(float minCutoff = 1.8f, float beta = 6.0f, float dCutoff = 1.0f)
        {
            this.minCutoff = Math.Max(minCutoff, 0.01f);
            this.beta = Math.Max(beta, 0f);
            this.dCutoff = Math.Max(dCutoff, 0.01f);
        }

        public void Reset()
        {
            hasValue = false;
            lastValue = 0f;
            filteredDerivative = 0f;
        }

        public float Filter(float value, float dt)
        {
            return FilterWithCutoffScale(value, dt, 1f);
        }

        public float FilterWithCutoffScale(float value, float dt, float cutoffScale)
        {
            float clampedDt = ClampDt(dt);
            if (!hasValue)
            {
                hasValue = true;
                lastValue = value;
                filteredDerivative = 0f;
                return value;
            }

            float derivative = (value - lastValue) / clampedDt;
            float alphaD = ComputeAlpha(dCutoff, clampedDt);
            filteredDerivative = alphaD * derivative + (1f - alphaD) * filteredDerivative;

            float scale = Math.Max(cutoffScale, 0.05f);
            float cutoff = (minCutoff * scale) + beta * Math.Abs(filteredDerivative);
            float alpha = ComputeAlpha(cutoff, clampedDt);
            lastValue = alpha * value + (1f - alpha) * lastValue;
            return lastValue;
        }

        internal static float ClampDt(float dt)
        {
            if (dt < 1e-4f) return 1e-4f;
            if (dt > 0.25f) return 0.25f;
            return dt;
        }

        internal static float ComputeAlpha(float cutoff, float dt)
        {
            double tau = 1.0 / (2.0 * Math.PI * Math.Max(cutoff, 1e-4f));
            return (float)(1.0 / (1.0 + tau / dt));
        }
    }

    /// <summary>
    /// Adaptive One-Euro filter for a 7-DoF pose (position + shortest-hemisphere SLERP quaternion).
    /// </summary>
    public sealed class OneEuroPoseFilter
    {
        private readonly OneEuroScalarFilter pxFilter;
        private readonly OneEuroScalarFilter pyFilter;
        private readonly OneEuroScalarFilter pzFilter;
        private readonly float rotMinCutoff;
        private readonly float rotBeta;
        private readonly OneEuroScalarFilter angVelFilter;

        private bool hasPose;
        private HandJointPoseData lastPose;

        public bool HasValue => hasPose;
        public HandJointPoseData LastPose => lastPose;

        public OneEuroPoseFilter(
            float posMinCutoff = 1.8f,
            float posBeta = 6.0f,
            float rotMinCutoff = 2.2f,
            float rotBeta = 4.0f)
        {
            pxFilter = new OneEuroScalarFilter(posMinCutoff, posBeta);
            pyFilter = new OneEuroScalarFilter(posMinCutoff, posBeta);
            pzFilter = new OneEuroScalarFilter(posMinCutoff, posBeta);
            this.rotMinCutoff = Math.Max(rotMinCutoff, 0.01f);
            this.rotBeta = Math.Max(rotBeta, 0f);
            angVelFilter = new OneEuroScalarFilter(1.0f, 0f);
        }

        public void Reset()
        {
            hasPose = false;
            lastPose = HandJointPoseData.Identity;
            pxFilter.Reset();
            pyFilter.Reset();
            pzFilter.Reset();
            angVelFilter.Reset();
        }

        public HandJointPoseData Filter(in HandJointPoseData raw, float dt)
        {
            float clampedDt = OneEuroScalarFilter.ClampDt(dt);
            NormalizeQuaternion(raw.rx, raw.ry, raw.rz, raw.rw, out float nrx, out float nry, out float nrz, out float nrw);

            if (!hasPose)
            {
                hasPose = true;
                lastPose = new HandJointPoseData
                {
                    statusFlags = raw.statusFlags,
                    px = pxFilter.Filter(raw.px, clampedDt),
                    py = pyFilter.Filter(raw.py, clampedDt),
                    pz = pzFilter.Filter(raw.pz, clampedDt),
                    rx = nrx,
                    ry = nry,
                    rz = nrz,
                    rw = nrw
                };
                return lastPose;
            }

            float fpx = pxFilter.Filter(raw.px, clampedDt);
            float fpy = pyFilter.Filter(raw.py, clampedDt);
            float fpz = pzFilter.Filter(raw.pz, clampedDt);

            // Enforce shortest-hemisphere interpolation against previous filtered orientation.
            float dot = lastPose.rx * nrx + lastPose.ry * nry + lastPose.rz * nrz + lastPose.rw * nrw;
            if (dot < 0f)
            {
                nrx = -nrx;
                nry = -nry;
                nrz = -nrz;
                nrw = -nrw;
                dot = -dot;
            }
            if (dot > 1f) dot = 1f;

            float angle = 2f * (float)Math.Acos(dot);
            float smoothedVel = angVelFilter.Filter(angle / clampedDt, clampedDt);
            float rotCutoff = rotMinCutoff + rotBeta * Math.Abs(smoothedVel);
            float alphaR = OneEuroScalarFilter.ComputeAlpha(rotCutoff, clampedDt);

            SlerpNormalized(
                lastPose.rx, lastPose.ry, lastPose.rz, lastPose.rw,
                nrx, nry, nrz, nrw,
                alphaR,
                out float frx, out float fry, out float frz, out float frw);

            lastPose = new HandJointPoseData
            {
                statusFlags = raw.statusFlags,
                px = fpx,
                py = fpy,
                pz = fpz,
                rx = frx,
                ry = fry,
                rz = frz,
                rw = frw
            };
            return lastPose;
        }

        private static void SlerpNormalized(
            float ax, float ay, float az, float aw,
            float bx, float by, float bz, float bw,
            float t,
            out float ox, out float oy, out float oz, out float ow)
        {
            float dot = ax * bx + ay * by + az * bz + aw * bw;
            if (dot > 0.9995f)
            {
                NormalizeQuaternion(
                    ax + t * (bx - ax),
                    ay + t * (by - ay),
                    az + t * (bz - az),
                    aw + t * (bw - aw),
                    out ox, out oy, out oz, out ow);
                return;
            }

            if (dot < -1f) dot = -1f;
            if (dot > 1f) dot = 1f;
            double theta0 = Math.Acos(dot);
            double theta = theta0 * t;
            double sinTheta = Math.Sin(theta);
            double sinTheta0 = Math.Sin(theta0);
            float s0 = (float)(Math.Cos(theta) - dot * sinTheta / sinTheta0);
            float s1 = (float)(sinTheta / sinTheta0);

            NormalizeQuaternion(
                s0 * ax + s1 * bx,
                s0 * ay + s1 * by,
                s0 * az + s1 * bz,
                s0 * aw + s1 * bw,
                out ox, out oy, out oz, out ow);
        }

        private static void NormalizeQuaternion(
            float x, float y, float z, float w,
            out float nx, out float ny, out float nz, out float nw)
        {
            double magSq = (double)x * x + (double)y * y + (double)z * z + (double)w * w;
            if (magSq < 1e-12)
            {
                nx = 0f;
                ny = 0f;
                nz = 0f;
                nw = 1f;
                return;
            }
            float inv = (float)(1.0 / Math.Sqrt(magSq));
            nx = x * inv;
            ny = y * inv;
            nz = z * inv;
            nw = w * inv;
        }
    }

    /// <summary>
    /// 26-joint skeleton smoother with transient tracking-loss grace hold to prevent flicker
    /// during brief self-occlusion frames.
    /// </summary>
    public sealed class HandSkeletonFilter
    {
        private readonly OneEuroPoseFilter[] jointFilters = new OneEuroPoseFilter[HandJointUdpPacket.JointCount];
        private readonly HandJointPoseData[] lastOutputJoints = new HandJointPoseData[HandJointUdpPacket.JointCount];
        private readonly OneEuroScalarFilter scaleFilter = new OneEuroScalarFilter(1.2f, 0.5f);
        private readonly double trackingGraceSeconds;

        private bool hasTimestamp;
        private double lastTimestamp;
        private bool wasRawTracked;
        private bool hasLastTrackedTime;
        private double lastTrackedTime;

        public HandSkeletonFilter(double trackingGraceSeconds = 0.12)
        {
            this.trackingGraceSeconds = Math.Max(trackingGraceSeconds, 0.0);
            for (int i = 0; i < jointFilters.Length; i++)
            {
                jointFilters[i] = new OneEuroPoseFilter();
                lastOutputJoints[i] = HandJointPoseData.Identity;
            }
        }

        public void Reset()
        {
            hasTimestamp = false;
            lastTimestamp = 0.0;
            wasRawTracked = false;
            hasLastTrackedTime = false;
            lastTrackedTime = 0.0;
            scaleFilter.Reset();
            for (int i = 0; i < jointFilters.Length; i++)
            {
                jointFilters[i].Reset();
                lastOutputJoints[i] = HandJointPoseData.Identity;
            }
        }

        public void Update(
            bool rawTracked,
            double nowSeconds,
            float rawScale,
            byte rawFlags,
            HandJointPoseData[] rawJoints,
            ref HandFrameData outputFrame,
            out bool isVisualTracked,
            out bool isInGraceHold)
        {
            float dt = hasTimestamp && nowSeconds > lastTimestamp
                ? (float)(nowSeconds - lastTimestamp)
                : (1f / 60f);
            lastTimestamp = nowSeconds;
            hasTimestamp = true;

            if (outputFrame.joints == null || outputFrame.joints.Length != HandJointUdpPacket.JointCount)
                outputFrame.joints = new HandJointPoseData[HandJointUdpPacket.JointCount];

            if (rawTracked && rawJoints != null)
            {
                if (!wasRawTracked)
                {
                    for (int i = 0; i < jointFilters.Length; i++)
                        jointFilters[i].Reset();
                    scaleFilter.Reset();
                }

                wasRawTracked = true;
                hasLastTrackedTime = true;
                lastTrackedTime = nowSeconds;

                float validScale = rawScale > 0.01f ? rawScale : 1f;
                outputFrame.handScale = scaleFilter.Filter(validScale, dt);
                outputFrame.flags = (byte)(rawFlags | (byte)HandPacketFlags.Tracked);

                int count = Math.Min(HandJointUdpPacket.JointCount, rawJoints.Length);
                for (int i = 0; i < count; i++)
                {
                    HandJointPoseData src = rawJoints[i];
                    bool hasValidPose = (src.statusFlags & (byte)(HandJointStatusFlags.PositionValid | HandJointStatusFlags.OrientationValid)) != 0;
                    HandJointPoseData filtered;
                    if (hasValidPose)
                    {
                        filtered = jointFilters[i].Filter(in src, dt);
                    }
                    else if (jointFilters[i].HasValue)
                    {
                        filtered = jointFilters[i].LastPose;
                        filtered.statusFlags = (byte)(filtered.statusFlags & ~(byte)(HandJointStatusFlags.PositionTracked | HandJointStatusFlags.OrientationTracked));
                    }
                    else
                    {
                        filtered = src;
                    }

                    lastOutputJoints[i] = filtered;
                    outputFrame.joints[i] = filtered;
                }

                isVisualTracked = true;
                isInGraceHold = false;
                return;
            }

            bool withinGrace = hasLastTrackedTime &&
                               nowSeconds >= lastTrackedTime &&
                               (nowSeconds - lastTrackedTime) <= trackingGraceSeconds;
            wasRawTracked = false;

            if (withinGrace)
            {
                outputFrame.handScale = scaleFilter.HasValue ? scaleFilter.LastValue : 1f;
                outputFrame.flags = (byte)HandPacketFlags.Tracked;

                for (int i = 0; i < HandJointUdpPacket.JointCount; i++)
                {
                    HandJointPoseData held = lastOutputJoints[i];
                    held.statusFlags = (byte)(held.statusFlags & ~(byte)(HandJointStatusFlags.PositionTracked | HandJointStatusFlags.OrientationTracked));
                    outputFrame.joints[i] = held;
                }

                isVisualTracked = true;
                isInGraceHold = true;
                return;
            }

            Reset();
            outputFrame.flags = 0;
            outputFrame.handScale = 1f;
            for (int i = 0; i < HandJointUdpPacket.JointCount; i++)
                outputFrame.joints[i] = HandJointPoseData.Identity;

            isVisualTracked = false;
            isInGraceHold = false;
        }
    }

    /// <summary>
    /// Debounces index-thumb pinch state using dual enter/exit thresholds on pinch strength
    /// and 3D thumb-tip to index-tip distance to prevent rapid click toggling.
    /// </summary>
    public sealed class PinchHysteresisFilter
    {
        private readonly float enterStrength;
        private readonly float exitStrength;
        private readonly float enterDistanceMeters;
        private readonly float exitDistanceMeters;

        public bool IsPinching { get; private set; }

        public PinchHysteresisFilter(
            float enterStrength = 0.72f,
            float exitStrength = 0.35f,
            float enterDistanceMeters = 0.018f,
            float exitDistanceMeters = 0.032f)
        {
            this.enterStrength = enterStrength;
            this.exitStrength = exitStrength;
            this.enterDistanceMeters = enterDistanceMeters;
            this.exitDistanceMeters = exitDistanceMeters;
        }

        public void Reset()
        {
            IsPinching = false;
        }

        public bool Update(float touchStrength, bool sdkPinchFlag, float thumbIndexDistanceMeters, bool hasValidDistance)
        {
            if (!IsPinching)
            {
                bool strengthTriggered = touchStrength >= enterStrength;
                bool distanceTriggered = hasValidDistance && thumbIndexDistanceMeters <= enterDistanceMeters;
                bool sdkTriggered = sdkPinchFlag && touchStrength >= 0.55f;
                if (strengthTriggered || distanceTriggered || sdkTriggered)
                    IsPinching = true;
            }
            else
            {
                bool strengthReleased = touchStrength <= exitStrength &&
                                        !sdkPinchFlag &&
                                        (!hasValidDistance || thumbIndexDistanceMeters > enterDistanceMeters);
                bool distanceReleased = hasValidDistance &&
                                        thumbIndexDistanceMeters >= exitDistanceMeters &&
                                        touchStrength < enterStrength;
                if (strengthReleased || distanceReleased)
                    IsPinching = false;
            }

            return IsPinching;
        }
    }

    /// <summary>
    /// Detects a deliberate bimanual gesture: both hands dorsal-up (back of hand facing +Y),
    /// closed into fists for at least <see cref="armHoldSeconds"/>, then opened to toggle
    /// robot arm follow (virtual Controller Right Grip held/pressed/released).
    /// </summary>
    public sealed class DorsalFistFollowGesture
    {
        private enum Stage : byte
        {
            Idle = 0,
            FistHolding = 1,
            Armed = 2
        }

        private readonly float dorsalEnterMinY;
        private readonly float dorsalHoldMinY;
        private readonly double armHoldSeconds;
        private readonly double maxArmedSeconds;
        private readonly double cooldownSeconds;
        private readonly double trackingDropGraceSeconds;

        private Stage stage = Stage.Idle;
        private double fistStartTime;
        private double armedTime;
        private double lastToggleTime = double.NegativeInfinity;
        private double lastValidWhileArmedTime = double.NegativeInfinity;
        private bool pendingPressed;
        private bool pendingReleased;

        private static readonly int[][] FingerJointTriplets =
        {
            new[] { 6, 7, 10 },
            new[] { 11, 12, 15 },
            new[] { 16, 17, 20 },
            new[] { 21, 22, 25 }
        };

        public bool IsArmFollowEnabled { get; private set; }
        public bool BothDorsalUp { get; private set; }
        public bool BothFistArmed => stage == Stage.Armed;

        public DorsalFistFollowGesture(
            float dorsalEnterMinY = 0.65f,
            float dorsalHoldMinY = 0.45f,
            double armHoldSeconds = 0.25,
            double maxArmedSeconds = 4.0,
            double cooldownSeconds = 0.6,
            double trackingDropGraceSeconds = 0.20)
        {
            this.dorsalEnterMinY = dorsalEnterMinY;
            this.dorsalHoldMinY = dorsalHoldMinY;
            this.armHoldSeconds = Math.Max(armHoldSeconds, 0.05);
            this.maxArmedSeconds = Math.Max(maxArmedSeconds, 0.5);
            this.cooldownSeconds = Math.Max(cooldownSeconds, 0.0);
            this.trackingDropGraceSeconds = Math.Max(trackingDropGraceSeconds, 0.0);
        }

        public void Reset(bool emitReleaseIfFollowing)
        {
            bool wasFollowing = IsArmFollowEnabled;
            stage = Stage.Idle;
            BothDorsalUp = false;
            IsArmFollowEnabled = false;
            if (wasFollowing && emitReleaseIfFollowing)
                pendingReleased = true;
            else
                pendingPressed = false;
        }

        public void Update(
            double nowSeconds,
            bool leftValid,
            in HandFrameData leftFrame,
            bool rightValid,
            in HandFrameData rightFrame,
            out bool armedJustEntered,
            out bool toggled,
            out bool nowFollowing)
        {
            armedJustEntered = false;
            toggled = false;
            nowFollowing = IsArmFollowEnabled;

            if (!leftValid || !rightValid || leftFrame.joints == null || rightFrame.joints == null ||
                leftFrame.joints.Length < HandJointUdpPacket.JointCount ||
                rightFrame.joints.Length < HandJointUdpPacket.JointCount)
            {
                BothDorsalUp = false;
                if (stage == Stage.Armed &&
                    nowSeconds >= lastValidWhileArmedTime &&
                    (nowSeconds - lastValidWhileArmedTime) <= trackingDropGraceSeconds)
                {
                    return;
                }

                stage = Stage.Idle;
                return;
            }

            float minDorsal = stage == Stage.Idle ? dorsalEnterMinY : dorsalHoldMinY;
            bool leftDorsalUp = IsDorsalFacingUp(HandSide.Left, leftFrame.joints, minDorsal);
            bool rightDorsalUp = IsDorsalFacingUp(HandSide.Right, rightFrame.joints, minDorsal);
            bool bothDorsal = leftDorsalUp && rightDorsalUp;
            BothDorsalUp = bothDorsal;

            EvaluateFingers(leftFrame.joints, out bool leftFist, out bool leftOpen);
            EvaluateFingers(rightFrame.joints, out bool rightFist, out bool rightOpen);
            bool bothFistClosed = leftFist && rightFist;
            bool bothHandsOpen = leftOpen && rightOpen;

            if (stage == Stage.Idle)
            {
                if (nowSeconds - lastToggleTime >= cooldownSeconds && bothDorsal && bothFistClosed)
                {
                    stage = Stage.FistHolding;
                    fistStartTime = nowSeconds;
                }
                return;
            }

            if (stage == Stage.FistHolding)
            {
                if (!bothDorsal || !bothFistClosed)
                {
                    stage = Stage.Idle;
                    return;
                }

                if (nowSeconds - fistStartTime >= armHoldSeconds)
                {
                    stage = Stage.Armed;
                    armedTime = nowSeconds;
                    lastValidWhileArmedTime = nowSeconds;
                    armedJustEntered = true;
                }
                return;
            }

            // Stage.Armed: wait for both dorsal-up hands to open.
            lastValidWhileArmedTime = nowSeconds;
            if (!bothDorsal || (nowSeconds - armedTime) > maxArmedSeconds)
            {
                stage = Stage.Idle;
                return;
            }

            if (bothHandsOpen)
            {
                IsArmFollowEnabled = !IsArmFollowEnabled;
                if (IsArmFollowEnabled)
                    pendingPressed = true;
                else
                    pendingReleased = true;

                lastToggleTime = nowSeconds;
                stage = Stage.Idle;
                toggled = true;
                nowFollowing = IsArmFollowEnabled;
            }
        }

        public byte ConsumeControlFlags()
        {
            HandControlFlags flags = HandControlFlags.None;
            if (IsArmFollowEnabled)
                flags |= HandControlFlags.ArmFollowEnabled;
            if (pendingPressed)
                flags |= HandControlFlags.ArmFollowPressed;
            if (pendingReleased)
                flags |= HandControlFlags.ArmFollowReleased;
            if (BothDorsalUp)
                flags |= HandControlFlags.BothDorsalUp;
            if (BothFistArmed)
                flags |= HandControlFlags.BothFistArmed;

            pendingPressed = false;
            pendingReleased = false;
            return (byte)flags;
        }

        private static bool IsDorsalFacingUp(HandSide side, HandJointPoseData[] joints, float minUpY)
        {
            if (!TryComputeDorsalNormal(side, joints, out _, out float ny, out _))
                return false;
            return ny >= minUpY;
        }

        internal static bool TryComputeDorsalNormal(
            HandSide side,
            HandJointPoseData[] joints,
            out float nx,
            out float ny,
            out float nz)
        {
            nx = 0f;
            ny = 0f;
            nz = 0f;
            if (!HasPosValid(joints[1]) || !HasPosValid(joints[6]) || !HasPosValid(joints[21]))
                return false;

            float vx1 = joints[6].px - joints[1].px;
            float vy1 = joints[6].py - joints[1].py;
            float vz1 = joints[6].pz - joints[1].pz;

            float vx2 = joints[21].px - joints[1].px;
            float vy2 = joints[21].py - joints[1].py;
            float vz2 = joints[21].pz - joints[1].pz;

            // Unity left-handed cross product verified against PICO HandLeft/HandRight prefabs:
            // Left dorsal normal = Cross(vLit, vIdx), Right dorsal normal = Cross(vIdx, vLit).
            float rx, ry, rz;
            if (side == HandSide.Left)
            {
                rx = vy2 * vz1 - vz2 * vy1;
                ry = vz2 * vx1 - vx2 * vz1;
                rz = vx2 * vy1 - vy2 * vx1;
            }
            else
            {
                rx = vy1 * vz2 - vz1 * vy2;
                ry = vz1 * vx2 - vx1 * vz2;
                rz = vx1 * vy2 - vy1 * vx2;
            }

            double magSq = (double)rx * rx + (double)ry * ry + (double)rz * rz;
            if (magSq < 1e-8)
                return false;

            float inv = (float)(1.0 / Math.Sqrt(magSq));
            nx = rx * inv;
            ny = ry * inv;
            nz = rz * inv;
            return true;
        }

        internal static void EvaluateFingers(HandJointPoseData[] joints, out bool isFist, out bool isOpen)
        {
            ComputeFingerCurlMetrics(joints, out int validFingers, out int closedCount, out int openCount, out float avgRatio, out float avgDot);
            if (validFingers < 3)
            {
                isFist = false;
                isOpen = false;
                return;
            }

            isFist = closedCount >= 3 && avgRatio <= 0.85f && avgDot <= 0.30f;
            isOpen = openCount >= 3 && avgRatio >= 1.05f && avgDot >= 0.55f;
        }

        internal static bool IsReasonablyExtendedForPrayer(HandJointPoseData[] joints)
        {
            ComputeFingerCurlMetrics(joints, out int validFingers, out _, out _, out float avgRatio, out float avgDot);
            return validFingers >= 2 && avgRatio >= 0.90f && avgDot >= 0.25f;
        }

        private static void ComputeFingerCurlMetrics(
            HandJointPoseData[] joints,
            out int validFingers,
            out int closedCount,
            out int openCount,
            out float avgRatio,
            out float avgDot)
        {
            validFingers = 0;
            closedCount = 0;
            openCount = 0;
            avgRatio = 0f;
            avgDot = 0f;

            if (!HasPosValid(joints[0]) || !HasPosValid(joints[1]) || !HasPosValid(joints[12]))
                return;

            float rawRef = Distance(joints[1], joints[12]);
            float refLen = rawRef < 0.055f ? 0.055f : (rawRef > 0.14f ? 0.14f : rawRef);

            float sumRatio = 0f;
            float sumDot = 0f;

            for (int f = 0; f < FingerJointTriplets.Length; f++)
            {
                int metaIdx = FingerJointTriplets[f][0];
                int proxIdx = FingerJointTriplets[f][1];
                int tipIdx = FingerJointTriplets[f][2];

                if (!HasPosValid(joints[metaIdx]) || !HasPosValid(joints[proxIdx]) || !HasPosValid(joints[tipIdx]))
                    continue;

                float tipToPalmRatio = Distance(joints[tipIdx], joints[0]) / refLen;
                float dx1 = joints[proxIdx].px - joints[metaIdx].px;
                float dy1 = joints[proxIdx].py - joints[metaIdx].py;
                float dz1 = joints[proxIdx].pz - joints[metaIdx].pz;
                float dx2 = joints[tipIdx].px - joints[proxIdx].px;
                float dy2 = joints[tipIdx].py - joints[proxIdx].py;
                float dz2 = joints[tipIdx].pz - joints[proxIdx].pz;

                double m1 = Math.Sqrt((double)dx1 * dx1 + (double)dy1 * dy1 + (double)dz1 * dz1);
                double m2 = Math.Sqrt((double)dx2 * dx2 + (double)dy2 * dy2 + (double)dz2 * dz2);
                if (m1 < 1e-5 || m2 < 1e-5)
                    continue;

                float foldDot = (float)(((double)dx1 * dx2 + (double)dy1 * dy2 + (double)dz1 * dz2) / (m1 * m2));

                validFingers++;
                sumRatio += tipToPalmRatio;
                sumDot += foldDot;

                if (tipToPalmRatio <= 0.88f && foldDot <= 0.35f)
                    closedCount++;
                if (tipToPalmRatio >= 1.02f && foldDot >= 0.55f)
                    openCount++;
            }

            if (validFingers > 0)
            {
                avgRatio = sumRatio / validFingers;
                avgDot = sumDot / validFingers;
            }
        }

        internal static bool HasPosValid(in HandJointPoseData joint)
        {
            return (joint.statusFlags & (byte)HandJointStatusFlags.PositionValid) != 0;
        }

        internal static float Distance(in HandJointPoseData a, in HandJointPoseData b)
        {
            double dx = a.px - b.px;
            double dy = a.py - b.py;
            double dz = a.pz - b.pz;
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }

    /// <summary>
    /// Detects a deliberate bimanual palms-together hold gesture ("合掌回零") and emits
    /// a one-shot <see cref="HandControlFlags.RobotHomeTriggered"/> edge after holding
    /// for <see cref="holdSeconds"/>. Pure C# with no UnityEngine dependency.
    /// </summary>
    public sealed class PalmsTogetherHomeGesture
    {
        private enum Stage : byte
        {
            Idle = 0,
            Holding = 1,
            TriggeredWaitRelease = 2
        }

        private readonly float enterMaxPalmDistanceMeters;
        private readonly float holdMaxPalmDistanceMeters;
        private readonly float maxTipDistanceMeters;
        private readonly float minOppositeNormalDot;
        private readonly float minInwardNormalDot;
        private readonly float minFingerAlignDot;
        private readonly double holdSeconds;
        private readonly double cooldownSeconds;
        private readonly double trackingDropGraceSeconds;

        private Stage stage = Stage.Idle;
        private double holdStartTime;
        private double lastValidTime = double.NegativeInfinity;
        private double lastTriggerTime = double.NegativeInfinity;
        private bool pendingTriggered;

        public bool IsHolding => stage == Stage.Holding;
        public float HoldProgress { get; private set; }
        public bool JustTriggeredPending => pendingTriggered;

        public PalmsTogetherHomeGesture(
            float enterMaxPalmDistanceMeters = 0.115f,
            float holdMaxPalmDistanceMeters = 0.145f,
            float maxTipDistanceMeters = 0.135f,
            float minOppositeNormalDot = -0.42f,
            float minInwardNormalDot = 0.30f,
            float minFingerAlignDot = 0.45f,
            double holdSeconds = 0.65,
            double cooldownSeconds = 2.0,
            double trackingDropGraceSeconds = 0.35)
        {
            this.enterMaxPalmDistanceMeters = Math.Max(enterMaxPalmDistanceMeters, 0.03f);
            this.holdMaxPalmDistanceMeters = Math.Max(holdMaxPalmDistanceMeters, this.enterMaxPalmDistanceMeters);
            this.maxTipDistanceMeters = Math.Max(maxTipDistanceMeters, 0.04f);
            this.minOppositeNormalDot = minOppositeNormalDot;
            this.minInwardNormalDot = minInwardNormalDot;
            this.minFingerAlignDot = minFingerAlignDot;
            this.holdSeconds = Math.Max(holdSeconds, 0.1);
            this.cooldownSeconds = Math.Max(cooldownSeconds, 0.0);
            this.trackingDropGraceSeconds = Math.Max(trackingDropGraceSeconds, 0.0);
        }

        public void Reset()
        {
            stage = Stage.Idle;
            HoldProgress = 0f;
            pendingTriggered = false;
        }

        public void Update(
            double nowSeconds,
            bool leftValid,
            in HandFrameData leftFrame,
            bool rightValid,
            in HandFrameData rightFrame,
            out bool triggered)
        {
            triggered = false;

            bool hasJoints = leftValid && rightValid &&
                             leftFrame.joints != null && rightFrame.joints != null &&
                             leftFrame.joints.Length >= HandJointUdpPacket.JointCount &&
                             rightFrame.joints.Length >= HandJointUdpPacket.JointCount;

            if (!hasJoints)
            {
                if (stage == Stage.Holding &&
                    nowSeconds >= lastValidTime &&
                    (nowSeconds - lastValidTime) <= trackingDropGraceSeconds)
                {
                    return;
                }

                stage = Stage.Idle;
                HoldProgress = 0f;
                return;
            }

            bool isHoldingOrLatched = stage != Stage.Idle;
            bool isPalmsTogether = EvaluatePalmsTogether(
                in leftFrame,
                in rightFrame,
                isHoldingOrLatched ? holdMaxPalmDistanceMeters : enterMaxPalmDistanceMeters,
                isHoldingOrLatched ? maxTipDistanceMeters + 0.025f : maxTipDistanceMeters);

            if (stage == Stage.TriggeredWaitRelease)
            {
                HoldProgress = 0f;
                if (!isPalmsTogether)
                    stage = Stage.Idle;
                return;
            }

            if (stage == Stage.Idle)
            {
                HoldProgress = 0f;
                if (isPalmsTogether && (nowSeconds - lastTriggerTime >= cooldownSeconds))
                {
                    stage = Stage.Holding;
                    holdStartTime = nowSeconds;
                    lastValidTime = nowSeconds;
                }
                return;
            }

            // Stage.Holding
            if (!isPalmsTogether)
            {
                stage = Stage.Idle;
                HoldProgress = 0f;
                return;
            }

            lastValidTime = nowSeconds;
            double elapsed = nowSeconds - holdStartTime;
            double ratio = elapsed / holdSeconds;
            HoldProgress = ratio <= 0.0 ? 0f : (ratio >= 1.0 ? 1f : (float)ratio);

            if (elapsed >= holdSeconds)
            {
                pendingTriggered = true;
                lastTriggerTime = nowSeconds;
                stage = Stage.TriggeredWaitRelease;
                HoldProgress = 0f;
                triggered = true;
            }
        }

        public byte ConsumeControlFlags()
        {
            HandControlFlags flags = HandControlFlags.None;
            if (stage == Stage.Holding)
                flags |= HandControlFlags.PalmsTogetherHolding;
            if (pendingTriggered)
                flags |= HandControlFlags.RobotHomeTriggered;

            pendingTriggered = false;
            return (byte)flags;
        }

        private bool EvaluatePalmsTogether(
            in HandFrameData leftFrame,
            in HandFrameData rightFrame,
            float maxPalmDistance,
            float maxTipDistance)
        {
            HandJointPoseData[] lj = leftFrame.joints;
            HandJointPoseData[] rj = rightFrame.joints;

            DorsalFistFollowGesture.EvaluateFingers(lj, out bool leftFist, out _);
            DorsalFistFollowGesture.EvaluateFingers(rj, out bool rightFist, out _);
            if (leftFist || rightFist ||
                !DorsalFistFollowGesture.IsReasonablyExtendedForPrayer(lj) ||
                !DorsalFistFollowGesture.IsReasonablyExtendedForPrayer(rj))
            {
                return false;
            }

            if (!DorsalFistFollowGesture.HasPosValid(lj[0]) || !DorsalFistFollowGesture.HasPosValid(rj[0]))
                return false;

            float dxP = rj[0].px - lj[0].px;
            float dyP = rj[0].py - lj[0].py;
            float dzP = rj[0].pz - lj[0].pz;
            double palmDistSq = (double)dxP * dxP + (double)dyP * dyP + (double)dzP * dzP;
            float palmDist = (float)Math.Sqrt(palmDistSq);
            if (palmDist > maxPalmDistance)
                return false;

            if (!DorsalFistFollowGesture.TryComputeDorsalNormal(HandSide.Left, lj, out float ldx, out float ldy, out float ldz) ||
                !DorsalFistFollowGesture.TryComputeDorsalNormal(HandSide.Right, rj, out float rdx, out float rdy, out float rdz))
            {
                return false;
            }

            // Palm normals point opposite to dorsal normals.
            float lpx = -ldx, lpy = -ldy, lpz = -ldz;
            float rpx = -rdx, rpy = -rdy, rpz = -rdz;

            float normalDot = lpx * rpx + lpy * rpy + lpz * rpz;
            if (normalDot > minOppositeNormalDot)
                return false;

            if (palmDist > 0.025f)
            {
                float invDist = 1f / palmDist;
                float dirX = dxP * invDist;
                float dirY = dyP * invDist;
                float dirZ = dzP * invDist;

                float leftInwardDot = lpx * dirX + lpy * dirY + lpz * dirZ;
                float rightInwardDot = -(rpx * dirX + rpy * dirY + rpz * dirZ);
                if (leftInwardDot < minInwardNormalDot || rightInwardDot < minInwardNormalDot)
                    return false;
            }

            if (!DorsalFistFollowGesture.HasPosValid(lj[1]) || !DorsalFistFollowGesture.HasPosValid(lj[12]) ||
                !DorsalFistFollowGesture.HasPosValid(rj[1]) || !DorsalFistFollowGesture.HasPosValid(rj[12]))
            {
                return false;
            }

            if (!TryNormalizeDelta(lj[12], lj[1], out float lax, out float lay, out float laz) ||
                !TryNormalizeDelta(rj[12], rj[1], out float rax, out float ray, out float raz))
            {
                return false;
            }

            float alignDot = lax * rax + lay * ray + laz * raz;
            if (alignDot < minFingerAlignDot)
                return false;

            if (DorsalFistFollowGesture.HasPosValid(lj[15]) && DorsalFistFollowGesture.HasPosValid(rj[15]))
            {
                float tipDist = DorsalFistFollowGesture.Distance(lj[15], rj[15]);
                if (tipDist > maxTipDistance)
                    return false;
            }

            return true;
        }

        private static bool TryNormalizeDelta(
            in HandJointPoseData to,
            in HandJointPoseData from,
            out float nx,
            out float ny,
            out float nz)
        {
            float dx = to.px - from.px;
            float dy = to.py - from.py;
            float dz = to.pz - from.pz;
            double magSq = (double)dx * dx + (double)dy * dy + (double)dz * dz;
            if (magSq < 1e-8)
            {
                nx = 0f;
                ny = 0f;
                nz = 0f;
                return false;
            }
            float inv = (float)(1.0 / Math.Sqrt(magSq));
            nx = dx * inv;
            ny = dy * inv;
            nz = dz * inv;
            return true;
        }
    }
}
