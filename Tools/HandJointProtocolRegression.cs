using System;
using System.IO;
using HcTeleop.HandTracking;

namespace HcTeleop.Tests
{
    public static class HandJointProtocolRegression
    {
        public static int Main(string[] args)
        {
            string dumpPath = null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--dump-sample")
                    dumpPath = args[i + 1];
            }

            TestPacketRoundTrip(dumpPath);
            TestInvalidPacketsRejected();
            TestModeGateMutualExclusion();
            TestOneEuroScalarFilter();
            TestOneEuroPoseFilterAntipodalAndNorm();
            TestHandSkeletonFilterGraceHold();
            TestPinchHysteresisFilter();
            TestDorsalFistFollowGesture();
            TestPalmsTogetherHomeGesture();

            Console.WriteLine("HandJointProtocolRegression: ALL TESTS PASSED");
            return 0;
        }

        private static void TestPacketRoundTrip(string dumpPath)
        {
            HandFrameData frame = HandFrameData.CreateDefault(HandSide.Right);
            frame.sequence = 42u;
            frame.timestamp = 1234.56789;
            frame.flags = (byte)(HandPacketFlags.Tracked | HandPacketFlags.AimValid | HandPacketFlags.IndexPinching);
            frame.controlFlags = (byte)(HandControlFlags.ArmFollowEnabled | HandControlFlags.ArmFollowPressed | HandControlFlags.BothDorsalUp | HandControlFlags.RobotHomeTriggered | HandControlFlags.PalmsTogetherHolding);
            frame.handScale = 0.94f;
            frame.headPx = 0.1f;
            frame.headPy = 1.5f;
            frame.headPz = -0.25f;
            frame.headRx = 0.01f;
            frame.headRy = 0.02f;
            frame.headRz = 0.03f;
            frame.headRw = 0.999f;

            for (int i = 0; i < HandJointUdpPacket.JointCount; i++)
            {
                frame.joints[i] = new HandJointPoseData
                {
                    statusFlags = (byte)(HandJointStatusFlags.OrientationValid | HandJointStatusFlags.PositionValid | HandJointStatusFlags.PositionTracked),
                    px = 0.01f * (i + 1),
                    py = -0.02f * (i + 1),
                    pz = 0.03f * (i + 1),
                    rx = 0.001f * i,
                    ry = 0.002f * i,
                    rz = -0.003f * i,
                    rw = 0.995f
                };
            }

            byte[] buffer = new byte[HandJointUdpPacket.PacketSize];
            int written = HandJointUdpPacket.WritePacket(in frame, buffer);
            Assert(written == 807, $"Expected 807 bytes written, got {written}");

            if (!string.IsNullOrEmpty(dumpPath))
            {
                string dir = Path.GetDirectoryName(dumpPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllBytes(dumpPath, buffer);
            }

            Assert(HandJointUdpPacket.TryParsePacket(buffer, written, out HandFrameData parsed), "Round-trip parse failed");
            Assert(parsed.handSide == (byte)HandSide.Right, "handSide mismatch");
            Assert(parsed.sequence == 42u, "sequence mismatch");
            Assert(Math.Abs(parsed.timestamp - 1234.56789) < 1e-9, "timestamp mismatch");
            Assert(parsed.flags == frame.flags, "flags mismatch");
            Assert(parsed.controlFlags == frame.controlFlags, "controlFlags mismatch");
            Assert(Math.Abs(parsed.handScale - 0.94f) < 1e-6f, "handScale mismatch");
            Assert(parsed.jointCount == 26, "jointCount mismatch");
            Assert(Math.Abs(parsed.headPy - 1.5f) < 1e-6f, "headPy mismatch");

            for (int i = 0; i < HandJointUdpPacket.JointCount; i++)
            {
                Assert(parsed.joints[i].statusFlags == frame.joints[i].statusFlags, $"joint {i} statusFlags mismatch");
                Assert(Math.Abs(parsed.joints[i].px - frame.joints[i].px) < 1e-6f, $"joint {i} px mismatch");
                Assert(Math.Abs(parsed.joints[i].pz - frame.joints[i].pz) < 1e-6f, $"joint {i} pz mismatch");
                Assert(Math.Abs(parsed.joints[i].rw - frame.joints[i].rw) < 1e-6f, $"joint {i} rw mismatch");
            }
        }

        private static void TestInvalidPacketsRejected()
        {
            HandFrameData frame = HandFrameData.CreateDefault(HandSide.Left);
            byte[] valid = new byte[HandJointUdpPacket.PacketSize];
            HandJointUdpPacket.WritePacket(in frame, valid);

            Assert(!HandJointUdpPacket.TryParsePacket(valid, 806, out _), "Truncated packet should fail");

            byte[] badMagic = (byte[])valid.Clone();
            badMagic[0] = (byte)'X';
            Assert(!HandJointUdpPacket.TryParsePacket(badMagic, badMagic.Length, out _), "Bad magic should fail");

            byte[] badVersion = (byte[])valid.Clone();
            badVersion[4] = 99;
            Assert(!HandJointUdpPacket.TryParsePacket(badVersion, badVersion.Length, out _), "Bad version should fail");

            byte[] badSide = (byte[])valid.Clone();
            badSide[5] = 2;
            Assert(!HandJointUdpPacket.TryParsePacket(badSide, badSide.Length, out _), "Bad handSide should fail");

            byte[] badCount = (byte[])valid.Clone();
            badCount[24] = 27;
            Assert(!HandJointUdpPacket.TryParsePacket(badCount, badCount.Length, out _), "Bad jointCount should fail");
        }

        private static void TestModeGateMutualExclusion()
        {
            var gate = new TeleopModeGate(TeleopInputMode.Controller);
            Assert(gate.IsControllerMode && !gate.IsHandMode, "Initial mode must be Controller");
            Assert(gate.AllowsControllerTransmission(true), "Controller allowed when enabled");
            Assert(!gate.AllowsHandTransmission(true), "Hand must be disallowed in Controller Mode");

            bool changedSame = gate.TrySwitchMode(TeleopInputMode.Controller, true, out bool mustStopSame);
            Assert(!changedSame && !mustStopSame, "Same mode switch must be a no-op");

            bool changedToHand = gate.TrySwitchMode(TeleopInputMode.HandTracking, true, out bool mustStopToHand);
            Assert(changedToHand && mustStopToHand, "Switching to Hand while enabled must require stop");
            Assert(gate.IsHandMode && !gate.IsControllerMode, "Mode should now be HandTracking");
            Assert(!gate.AllowsControllerTransmission(true), "Controller must be blocked in Hand Mode");
            Assert(gate.AllowsHandTransmission(true), "Hand must be allowed in Hand Mode when enabled");

            TeleopInputMode back = gate.ToggleMode(false, out bool mustStopBack);
            Assert(back == TeleopInputMode.Controller && !mustStopBack, "Toggle back to Controller failed");
        }

        private static void TestOneEuroScalarFilter()
        {
            var filter = new OneEuroScalarFilter(1.5f, 8.0f);
            float dt = 1f / 60f;
            float first = filter.Filter(0.500f, dt);
            Assert(Math.Abs(first - 0.500f) < 1e-6f, "First sample should pass through unlagged");

            // Small stationary jitter (+/- 5mm) should be strongly attenuated
            float jitterSample = filter.Filter(0.505f, dt);
            Assert(jitterSample - 0.500f < 0.002f, "Small jitter should be attenuated below 2mm");

            // Fast large motion (+0.4m) should track quickly (adaptive beta)
            float y = jitterSample;
            for (int i = 0; i < 6; i++)
                y = filter.Filter(0.900f, dt);
            Assert(y > 0.80f, $"Fast step should converge rapidly, got {y}");
        }

        private static void TestOneEuroPoseFilterAntipodalAndNorm()
        {
            var poseFilter = new OneEuroPoseFilter();
            float dt = 1f / 60f;
            var q1 = new HandJointPoseData { statusFlags = 0x0F, px = 0f, py = 0f, pz = 0f, rx = 0f, ry = 0f, rz = 0f, rw = 1f };
            var f1 = poseFilter.Filter(in q1, dt);

            // Feed exact antipodal quaternion (-q, same rotation) with tiny perturbation
            var qAnti = new HandJointPoseData { statusFlags = 0x0F, px = 0f, py = 0f, pz = 0f, rx = -0.02f, ry = 0f, rz = 0f, rw = -0.9998f };
            var f2 = poseFilter.Filter(in qAnti, dt);

            float dot = f1.rx * f2.rx + f1.ry * f2.ry + f1.rz * f2.rz + f1.rw * f2.rw;
            Assert(dot > 0.99f, $"Shortest-hemisphere SLERP failed across antipodal sign flip (dot={dot})");

            double norm = Math.Sqrt(f2.rx * f2.rx + f2.ry * f2.ry + f2.rz * f2.rz + f2.rw * f2.rw);
            Assert(Math.Abs(norm - 1.0) < 1e-5, $"Filtered quaternion not normalized (norm={norm})");
        }

        private static void TestHandSkeletonFilterGraceHold()
        {
            var skel = new HandSkeletonFilter(trackingGraceSeconds: 0.12);
            HandJointPoseData[] raw = new HandJointPoseData[HandJointUdpPacket.JointCount];
            for (int i = 0; i < raw.Length; i++)
            {
                raw[i] = new HandJointPoseData
                {
                    statusFlags = (byte)(HandJointStatusFlags.OrientationValid | HandJointStatusFlags.PositionValid | HandJointStatusFlags.OrientationTracked | HandJointStatusFlags.PositionTracked),
                    px = 0.1f + 0.01f * i,
                    py = 1.2f,
                    pz = 0.3f,
                    rx = 0f, ry = 0f, rz = 0f, rw = 1f
                };
            }

            HandFrameData output = HandFrameData.CreateDefault(HandSide.Left);
            skel.Update(true, 10.00, 0.95f, (byte)HandPacketFlags.AimValid, raw, ref output, out bool vis1, out bool grace1);
            Assert(vis1 && !grace1, "Initial tracked frame should be visible without grace hold");
            Assert(Math.Abs(output.joints[10].px - 0.2f) < 1e-5f, "First frame joint position should match");

            // Drop tracking for 50ms -> must remain in grace hold preserving last position & clearing Tracked bit
            skel.Update(false, 10.05, 1.0f, 0, raw, ref output, out bool visGrace, out bool grace2);
            Assert(visGrace && grace2, "50ms dropout must stay in 120ms grace hold");
            Assert((output.flags & (byte)HandPacketFlags.Tracked) != 0, "Grace hold keeps hand Tracked flag");
            Assert((output.joints[10].statusFlags & (byte)HandJointStatusFlags.PositionTracked) == 0, "Grace hold clears PositionTracked bit");
            Assert((output.joints[10].statusFlags & (byte)HandJointStatusFlags.PositionValid) != 0, "Grace hold retains PositionValid bit");
            Assert(Math.Abs(output.joints[10].px - 0.2f) < 1e-5f, "Grace hold keeps last filtered joint pose");

            // Drop beyond 120ms (200ms) -> grace expires
            skel.Update(false, 10.20, 1.0f, 0, raw, ref output, out bool visExp, out bool graceExp);
            Assert(!visExp && !graceExp, "Grace must expire after 200ms");
            Assert(output.flags == 0, "Expired hand flags must zero out");

            // Re-acquire at distant new position -> filter reset must snap cleanly without lag
            raw[10].px = -0.6f;
            skel.Update(true, 10.22, 1.0f, 0, raw, ref output, out bool visReacq, out bool graceReacq);
            Assert(visReacq && !graceReacq && Math.Abs(output.joints[10].px - (-0.6f)) < 1e-5f, "Re-acquire must snap cleanly");
        }

        private static void TestPinchHysteresisFilter()
        {
            var pinch = new PinchHysteresisFilter(0.72f, 0.35f, 0.018f, 0.032f);
            Assert(!pinch.Update(0.50f, false, 0.04f, true), "Mid strength + wide tips should not trigger pinch");
            Assert(pinch.Update(0.75f, false, 0.025f, true), "High touchStrength should trigger pinch");
            // Drop slightly into deadband (0.50 > exitStrength 0.35): must remain pinching
            Assert(pinch.Update(0.50f, false, 0.024f, true), "Deadband must keep pinch latched");
            // Release cleanly below exitStrength + wide tips
            Assert(!pinch.Update(0.20f, false, 0.040f, true), "Low strength + wide tips must release pinch");
            // Distance-based close trigger (<= 18mm)
            Assert(pinch.Update(0.30f, false, 0.015f, true), "Tip distance <= 18mm must trigger pinch");
            // Distance-based release (>= 32mm with strength < enterStrength)
            Assert(!pinch.Update(0.40f, false, 0.035f, true), "Tip distance >= 32mm must release pinch");
        }

        private static HandFrameData BuildSyntheticGestureHand(HandSide side, bool dorsalUp, bool fistClosed)
        {
            HandFrameData frame = HandFrameData.CreateDefault(side);
            byte valid = (byte)(HandJointStatusFlags.PositionValid | HandJointStatusFlags.OrientationValid |
                                HandJointStatusFlags.PositionTracked | HandJointStatusFlags.OrientationTracked);

            // Base dorsal-up hand in referenceFrame: wrist at (0,0,0), fingers pointing +Z,
            // left index metacarpal at +X / little at -X (right hand mirrored X).
            float sideSign = side == HandSide.Left ? 1f : -1f;
            float signY = dorsalUp ? 1f : -1f;
            float flipX = dorsalUp ? 1f : -1f;
            void SetPose(int idx, float x, float y, float z)
            {
                frame.joints[idx] = new HandJointPoseData
                {
                    statusFlags = valid,
                    px = x * sideSign * flipX,
                    py = y * signY,
                    pz = z,
                    rx = 0f, ry = 0f, rz = 0f, rw = 1f
                };
            }

            SetPose(0, 0f, -0.005f, 0.048f); // Palm
            SetPose(1, 0f, 0f, 0f);          // Wrist
            SetPose(6, 0.020f, 0f, 0.022f);  // IndexMeta
            SetPose(11, 0f, 0f, 0.023f);     // MiddleMeta
            SetPose(16, -0.015f, 0f, 0.021f);// RingMeta
            SetPose(21, -0.022f, 0f, 0.020f);// LittleMeta

            float[] xCols = { 0.020f, 0f, -0.015f, -0.022f };
            int[] metaIds = { 6, 11, 16, 21 };
            int[] proxIds = { 7, 12, 17, 22 };
            int[] tipIds = { 10, 15, 20, 25 };

            for (int f = 0; f < 4; f++)
            {
                float x = xCols[f];
                SetPose(proxIds[f], x, 0f, 0.083f);
                if (fistClosed)
                {
                    // Curled sharply back toward palm/wrist (-Y downward & back toward palm z~0.045)
                    SetPose(tipIds[f], x, -0.035f, 0.045f);
                }
                else
                {
                    // Extended straight forward (+Z)
                    SetPose(tipIds[f], x, 0f, 0.165f);
                }
            }

            return frame;
        }

        private static void TestDorsalFistFollowGesture()
        {
            var gesture = new DorsalFistFollowGesture();
            HandFrameData leftPalmFist = BuildSyntheticGestureHand(HandSide.Left, dorsalUp: false, fistClosed: true);
            HandFrameData rightPalmFist = BuildSyntheticGestureHand(HandSide.Right, dorsalUp: false, fistClosed: true);
            HandFrameData leftPalmOpen = BuildSyntheticGestureHand(HandSide.Left, dorsalUp: false, fistClosed: false);
            HandFrameData rightPalmOpen = BuildSyntheticGestureHand(HandSide.Right, dorsalUp: false, fistClosed: false);

            // 1. Palm-up fist-then-open must NOT trigger
            gesture.Update(1.00, true, in leftPalmFist, true, in rightPalmFist, out bool a1, out bool t1, out _);
            gesture.Update(1.30, true, in leftPalmFist, true, in rightPalmFist, out bool a2, out bool t2, out _);
            gesture.Update(1.40, true, in leftPalmOpen, true, in rightPalmOpen, out bool a3, out bool t3, out _);
            Assert(!a1 && !a2 && !a3 && !t1 && !t2 && !t3 && !gesture.IsArmFollowEnabled, "Palm-up must not arm or toggle");

            HandFrameData leftDorsalFist = BuildSyntheticGestureHand(HandSide.Left, dorsalUp: true, fistClosed: true);
            HandFrameData rightDorsalFist = BuildSyntheticGestureHand(HandSide.Right, dorsalUp: true, fistClosed: true);
            HandFrameData leftDorsalOpen = BuildSyntheticGestureHand(HandSide.Left, dorsalUp: true, fistClosed: false);
            HandFrameData rightDorsalOpen = BuildSyntheticGestureHand(HandSide.Right, dorsalUp: true, fistClosed: false);

            // 2. Short fist (< 0.25s) must NOT arm
            gesture.Update(2.00, true, in leftDorsalFist, true, in rightDorsalFist, out bool sA1, out _, out _);
            gesture.Update(2.15, true, in leftDorsalFist, true, in rightDorsalFist, out bool sA2, out _, out _);
            gesture.Update(2.20, true, in leftDorsalOpen, true, in rightDorsalOpen, out _, out bool sT, out _);
            Assert(!sA1 && !sA2 && !sT && !gesture.BothFistArmed && !gesture.IsArmFollowEnabled, "Short hold < 0.25s must not toggle");

            // 3. Full dorsal-up fist hold (>= 0.25s) then open toggles ON
            gesture.Update(3.00, true, in leftDorsalFist, true, in rightDorsalFist, out bool onA0, out _, out _);
            Assert(!onA0, "Immediate first frame should not arm");
            gesture.Update(3.28, true, in leftDorsalFist, true, in rightDorsalFist, out bool onA1, out bool onT1, out _);
            Assert(onA1 && !onT1 && gesture.BothFistArmed, "Hold >= 0.25s should arm");
            gesture.Update(3.40, true, in leftDorsalOpen, true, in rightDorsalOpen, out _, out bool onT2, out bool nowFollowOn);
            Assert(onT2 && nowFollowOn && gesture.IsArmFollowEnabled && !gesture.BothFistArmed, "Opening after armed must toggle Follow ON");

            byte flagsOnEdge = gesture.ConsumeControlFlags();
            Assert((flagsOnEdge & (byte)HandControlFlags.ArmFollowEnabled) != 0, "Enabled bit missing");
            Assert((flagsOnEdge & (byte)HandControlFlags.ArmFollowPressed) != 0, "Pressed edge missing");
            Assert((flagsOnEdge & (byte)HandControlFlags.ArmFollowReleased) == 0, "Released edge unexpected");

            byte flagsSustained = gesture.ConsumeControlFlags();
            Assert((flagsSustained & (byte)HandControlFlags.ArmFollowEnabled) != 0, "Sustained Enabled bit missing");
            Assert((flagsSustained & (byte)HandControlFlags.ArmFollowPressed) == 0, "Pressed edge must be one-shot");

            // 4. Cooldown blocks immediate re-arm; after 0.6s cooldown, second fist+open toggles OFF
            gesture.Update(3.60, true, in leftDorsalFist, true, in rightDorsalFist, out _, out _, out _);
            gesture.Update(3.90, true, in leftDorsalFist, true, in rightDorsalFist, out bool coolA, out _, out _);
            Assert(!coolA && !gesture.BothFistArmed, "Cooldown should block re-arming within 0.6s");

            gesture.Update(4.20, true, in leftDorsalFist, true, in rightDorsalFist, out _, out _, out _);
            gesture.Update(4.50, true, in leftDorsalFist, true, in rightDorsalFist, out bool offA, out _, out _);
            Assert(offA && gesture.BothFistArmed, "Second gesture after cooldown should arm");
            gesture.Update(4.65, true, in leftDorsalOpen, true, in rightDorsalOpen, out _, out bool offT, out bool nowFollowOff);
            Assert(offT && !nowFollowOff && !gesture.IsArmFollowEnabled, "Second open should toggle Follow OFF");

            byte flagsOffEdge = gesture.ConsumeControlFlags();
            Assert((flagsOffEdge & (byte)HandControlFlags.ArmFollowEnabled) == 0, "Enabled bit should be cleared");
            Assert((flagsOffEdge & (byte)HandControlFlags.ArmFollowReleased) != 0, "Released edge missing on toggle OFF");

            // 5. Reset(emitReleaseIfFollowing: true) emits ArmFollowReleased
            gesture.Update(5.50, true, in leftDorsalFist, true, in rightDorsalFist, out _, out _, out _);
            gesture.Update(5.80, true, in leftDorsalFist, true, in rightDorsalFist, out _, out _, out _);
            gesture.Update(5.90, true, in leftDorsalOpen, true, in rightDorsalOpen, out _, out _, out _);
            Assert(gesture.IsArmFollowEnabled, "Should be following before reset");
            gesture.ConsumeControlFlags();
            gesture.Reset(emitReleaseIfFollowing: true);
            byte resetFlags = gesture.ConsumeControlFlags();
            Assert(!gesture.IsArmFollowEnabled && (resetFlags & (byte)HandControlFlags.ArmFollowReleased) != 0, "Reset must emit ArmFollowReleased");
        }

        private static HandFrameData BuildSyntheticPrayerHand(HandSide side, float palmX, bool palmsFacingEachOther, bool fistClosed)
        {
            HandFrameData frame = HandFrameData.CreateDefault(side);
            byte valid = (byte)(HandJointStatusFlags.PositionValid | HandJointStatusFlags.OrientationValid |
                                HandJointStatusFlags.PositionTracked | HandJointStatusFlags.OrientationTracked);

            // Hands point upright (+Y) with wrist near y=0, index closer to viewer (-Z), pinky away (+Z).
            // Left dorsal points -X (palm faces +X); Right dorsal points +X (palm faces -X).
            // Flipping zSign = -1 reverses both dorsal normals (back-to-back rejection check).
            float zSign = palmsFacingEachOther ? 1f : -1f;
            float fistInwardDir = (side == HandSide.Left ? 1f : -1f) * zSign;

            void SetPose(int idx, float dx, float y, float z)
            {
                frame.joints[idx] = new HandJointPoseData
                {
                    statusFlags = valid,
                    px = palmX + dx,
                    py = y,
                    pz = 0.30f + z * zSign,
                    rx = 0f, ry = 0f, rz = 0f, rw = 1f
                };
            }

            SetPose(0, 0f, 0.048f, 0f);       // Palm
            SetPose(1, 0f, 0f, 0f);           // Wrist
            SetPose(6, 0f, 0.022f, -0.020f);  // IndexMeta
            SetPose(11, 0f, 0.023f, 0f);      // MiddleMeta
            SetPose(16, 0f, 0.021f, 0.015f);  // RingMeta
            SetPose(21, 0f, 0.020f, 0.022f);  // LittleMeta

            float[] zCols = { -0.020f, 0f, 0.015f, 0.022f };
            int[] proxIds = { 7, 12, 17, 22 };
            int[] tipIds = { 10, 15, 20, 25 };

            for (int f = 0; f < 4; f++)
            {
                float z = zCols[f];
                SetPose(proxIds[f], 0f, 0.083f, z);
                if (fistClosed)
                    SetPose(tipIds[f], fistInwardDir * 0.035f, 0.045f, z);
                else
                    SetPose(tipIds[f], 0f, 0.165f, z);
            }

            return frame;
        }

        private static void TestPalmsTogetherHomeGesture()
        {
            var home = new PalmsTogetherHomeGesture();
            HandFrameData leftClose = BuildSyntheticPrayerHand(HandSide.Left, -0.025f, palmsFacingEachOther: true, fistClosed: false);
            HandFrameData rightClose = BuildSyntheticPrayerHand(HandSide.Right, 0.025f, palmsFacingEachOther: true, fistClosed: false);
            HandFrameData leftWide = BuildSyntheticPrayerHand(HandSide.Left, -0.15f, palmsFacingEachOther: true, fistClosed: false);
            HandFrameData rightWide = BuildSyntheticPrayerHand(HandSide.Right, 0.15f, palmsFacingEachOther: true, fistClosed: false);

            // 1. Wide hands must not hold or trigger
            home.Update(1.0, true, in leftWide, true, in rightWide, out bool tWide);
            Assert(!tWide && !home.IsHolding && home.HoldProgress == 0f, "Wide hands must not start hold");

            // 2. Back-to-back hands (palms outward) must be rejected
            HandFrameData leftBack = BuildSyntheticPrayerHand(HandSide.Left, -0.025f, palmsFacingEachOther: false, fistClosed: false);
            HandFrameData rightBack = BuildSyntheticPrayerHand(HandSide.Right, 0.025f, palmsFacingEachOther: false, fistClosed: false);
            home.Update(2.0, true, in leftBack, true, in rightBack, out _);
            home.Update(3.0, true, in leftBack, true, in rightBack, out bool tBack);
            Assert(!tBack && !home.IsHolding, "Back-to-back hands must not trigger home");

            // 3. Closed fists together must be rejected (requires open palms)
            HandFrameData leftFist = BuildSyntheticPrayerHand(HandSide.Left, -0.025f, palmsFacingEachOther: true, fistClosed: true);
            HandFrameData rightFist = BuildSyntheticPrayerHand(HandSide.Right, 0.025f, palmsFacingEachOther: true, fistClosed: true);
            home.Update(4.0, true, in leftFist, true, in rightFist, out _);
            home.Update(5.0, true, in leftFist, true, in rightFist, out bool tFist);
            Assert(!tFist && !home.IsHolding, "Fists together must not trigger home");

            // 4. Short touch (< 0.65s) must reset cleanly without triggering
            home.Update(6.0, true, in leftClose, true, in rightClose, out bool s0);
            Assert(!s0 && home.IsHolding, "Valid prayer pose must enter Holding");
            home.Update(6.325, true, in leftClose, true, in rightClose, out bool s1);
            Assert(!s1 && home.IsHolding && home.HoldProgress > 0.45f && home.HoldProgress < 0.55f, "Mid-hold progress expected ~0.5");
            home.Update(6.40, true, in leftWide, true, in rightWide, out bool s2);
            Assert(!s2 && !home.IsHolding && home.HoldProgress == 0f, "Separating before 0.65s must cancel hold");

            // 5. Full 0.65s hold (tolerating a 0.25s brief tracking drop mid-hold) triggers once
            home.Update(7.00, true, in leftClose, true, in rightClose, out _);
            home.Update(7.25, true, in leftClose, true, in rightClose, out _);
            home.Update(7.50, false, in leftClose, true, in rightClose, out bool dropTrig);
            Assert(!dropTrig && home.IsHolding, "250ms tracking drop within 350ms grace should keep Holding");
            home.Update(7.70, true, in leftClose, true, in rightClose, out bool fired);
            Assert(fired && !home.IsHolding, "Holding >= 0.65s must trigger RobotHome");

            byte flagsEdge = home.ConsumeControlFlags();
            Assert((flagsEdge & (byte)HandControlFlags.RobotHomeTriggered) != 0, "RobotHomeTriggered bit missing on edge");
            byte flagsNext = home.ConsumeControlFlags();
            Assert((flagsNext & (byte)HandControlFlags.RobotHomeTriggered) == 0, "RobotHomeTriggered must be one-shot");

            // 6. Continuing to hold palms together must NOT re-trigger until released + cooldown
            home.Update(9.50, true, in leftClose, true, in rightClose, out bool reTriggerWhileHeld);
            Assert(!reTriggerWhileHeld && !home.IsHolding, "Continuous hold must wait for palm separation");
            home.Update(9.60, true, in leftWide, true, in rightWide, out _);
            // Release done, cooldown is 2.0s from trigger time 7.70 (ends at 9.70) -> 9.65 still blocked
            home.Update(9.65, true, in leftClose, true, in rightClose, out _);
            Assert(!home.IsHolding, "Cooldown must block re-entry before 2.0s");
            // After cooldown (>= 9.70), holding again works
            home.Update(9.80, true, in leftClose, true, in rightClose, out _);
            Assert(home.IsHolding, "Post-cooldown hold should re-arm");
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("ASSERTION FAILED: " + message);
        }
    }
}
