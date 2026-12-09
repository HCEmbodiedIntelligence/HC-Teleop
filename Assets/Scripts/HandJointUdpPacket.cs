using System;
using System.Text;

namespace HcTeleop.HandTracking
{
    /// <summary>
    /// Mutually exclusive teleoperation input modes supported by HC-Teleop.
    /// </summary>
    public enum TeleopInputMode : byte
    {
        Controller = 0,
        HandTracking = 1
    }

    /// <summary>
    /// Hand side identifier encoded into PICH packets.
    /// </summary>
    public enum HandSide : byte
    {
        Left = 0,
        Right = 1
    }

    /// <summary>
    /// Bitmask values for <see cref="HandFrameData.flags"/>.
    /// </summary>
    [Flags]
    public enum HandPacketFlags : byte
    {
        None = 0,
        Tracked = 1 << 0,
        AimValid = 1 << 1,
        IndexPinching = 1 << 2,
        MiddlePinching = 1 << 3,
        RingPinching = 1 << 4,
        LittlePinching = 1 << 5,
        RayTouched = 1 << 6,
        StopPacket = 1 << 7
    }

    /// <summary>
    /// Bitmask values for per-joint <see cref="HandJointPoseData.statusFlags"/> (mirrors PICO HandLocationStatus low bits).
    /// </summary>
    [Flags]
    public enum HandJointStatusFlags : byte
    {
        None = 0,
        OrientationValid = 1 << 0,
        PositionValid = 1 << 1,
        OrientationTracked = 1 << 2,
        PositionTracked = 1 << 3
    }

    /// <summary>
    /// Bitmask values for <see cref="HandFrameData.controlFlags"/> representing
    /// gesture-driven teleop controls equivalent to Controller Right Grip.
    /// </summary>
    [Flags]
    public enum HandControlFlags : byte
    {
        None = 0,
        ArmFollowEnabled = 1 << 0,
        ArmFollowPressed = 1 << 1,
        ArmFollowReleased = 1 << 2,
        BothDorsalUp = 1 << 3,
        BothFistArmed = 1 << 4,
        RobotHomeTriggered = 1 << 5,
        PalmsTogetherHolding = 1 << 6
    }

    /// <summary>
    /// Single 7-DoF joint sample plus tracking status flags.
    /// Pure C# value type with no UnityEngine dependency.
    /// </summary>
    public struct HandJointPoseData
    {
        public byte statusFlags;
        public float px;
        public float py;
        public float pz;
        public float rx;
        public float ry;
        public float rz;
        public float rw;

        public static HandJointPoseData Identity => new HandJointPoseData
        {
            statusFlags = 0,
            px = 0f,
            py = 0f,
            pz = 0f,
            rx = 0f,
            ry = 0f,
            rz = 0f,
            rw = 1f
        };
    }

    /// <summary>
    /// Complete single-hand snapshot serialized into one PICH v1 UDP packet.
    /// </summary>
    public struct HandFrameData
    {
        public byte handSide;
        public uint sequence;
        public double timestamp;
        public byte flags;
        public byte controlFlags;
        public float handScale;
        public byte jointCount;

        public float headPx;
        public float headPy;
        public float headPz;
        public float headRx;
        public float headRy;
        public float headRz;
        public float headRw;

        public HandJointPoseData[] joints;

        public static HandFrameData CreateDefault(HandSide side)
        {
            var data = new HandFrameData
            {
                handSide = (byte)side,
                sequence = 0u,
                timestamp = 0.0,
                flags = 0,
                controlFlags = 0,
                handScale = 1f,
                jointCount = HandJointUdpPacket.JointCount,
                headPx = 0f,
                headPy = 0f,
                headPz = 0f,
                headRx = 0f,
                headRy = 0f,
                headRz = 0f,
                headRw = 1f,
                joints = new HandJointPoseData[HandJointUdpPacket.JointCount]
            };
            for (int i = 0; i < data.joints.Length; i++)
                data.joints[i] = HandJointPoseData.Identity;
            return data;
        }
    }

    /// <summary>
    /// Strictly mutually exclusive controller vs. hand-tracking mode state machine.
    /// Switching modes always reports whether active transmission must be stopped first.
    /// </summary>
    public sealed class TeleopModeGate
    {
        public TeleopInputMode CurrentMode { get; private set; }

        public bool IsControllerMode => CurrentMode == TeleopInputMode.Controller;
        public bool IsHandMode => CurrentMode == TeleopInputMode.HandTracking;

        public TeleopModeGate(TeleopInputMode initialMode = TeleopInputMode.Controller)
        {
            CurrentMode = initialMode;
        }

        public bool AllowsControllerTransmission(bool transmissionEnabled)
        {
            return transmissionEnabled && CurrentMode == TeleopInputMode.Controller;
        }

        public bool AllowsHandTransmission(bool transmissionEnabled)
        {
            return transmissionEnabled && CurrentMode == TeleopInputMode.HandTracking;
        }

        /// <summary>
        /// Switches the active input mode. Returns true if the mode changed,
        /// and outputs whether transmission should be stopped prior to switching.
        /// </summary>
        public bool TrySwitchMode(TeleopInputMode targetMode, bool transmissionCurrentlyEnabled, out bool mustStopTransmission)
        {
            if (targetMode == CurrentMode)
            {
                mustStopTransmission = false;
                return false;
            }

            mustStopTransmission = transmissionCurrentlyEnabled;
            CurrentMode = targetMode;
            return true;
        }

        public TeleopInputMode ToggleMode(bool transmissionCurrentlyEnabled, out bool mustStopTransmission)
        {
            TeleopInputMode next = CurrentMode == TeleopInputMode.Controller
                ? TeleopInputMode.HandTracking
                : TeleopInputMode.Controller;
            TrySwitchMode(next, transmissionCurrentlyEnabled, out mustStopTransmission);
            return CurrentMode;
        }
    }

    /// <summary>
    /// Binary serializer and parser for the HC-Teleop PICH v1 26-joint hand UDP packet (807 bytes, little-endian).
    /// Python struct format: &lt;4sBBIdBBfB7f26B182f
    /// </summary>
    public static class HandJointUdpPacket
    {
        public const string MagicString = "PICH";
        public const byte ProtocolVersion = 1;
        public const int DefaultPort = 5008;
        public const int JointCount = 26;
        public const int HeaderSize = 53;
        public const int StatusTableOffset = 53;
        public const int JointPoseOffset = 79;
        public const int PacketSize = 807;

        private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes(MagicString);

        public static int WritePacket(in HandFrameData frame, byte[] buffer)
        {
            if (buffer == null)
                throw new ArgumentNullException(nameof(buffer));
            if (buffer.Length < PacketSize)
                throw new ArgumentException($"Buffer must be at least {PacketSize} bytes.", nameof(buffer));

            byte count = frame.jointCount == 0 ? (byte)JointCount : Math.Min(frame.jointCount, (byte)JointCount);

            buffer[0] = MagicBytes[0];
            buffer[1] = MagicBytes[1];
            buffer[2] = MagicBytes[2];
            buffer[3] = MagicBytes[3];
            buffer[4] = ProtocolVersion;
            buffer[5] = frame.handSide;
            WriteUInt32LE(buffer, 6, frame.sequence);
            WriteDoubleLE(buffer, 10, frame.timestamp);
            buffer[18] = frame.flags;
            buffer[19] = frame.controlFlags;
            WriteSingleLE(buffer, 20, frame.handScale);
            buffer[24] = count;

            WriteSingleLE(buffer, 25, frame.headPx);
            WriteSingleLE(buffer, 29, frame.headPy);
            WriteSingleLE(buffer, 33, frame.headPz);
            WriteSingleLE(buffer, 37, frame.headRx);
            WriteSingleLE(buffer, 41, frame.headRy);
            WriteSingleLE(buffer, 45, frame.headRz);
            WriteSingleLE(buffer, 49, frame.headRw);

            HandJointPoseData[] joints = frame.joints;
            for (int i = 0; i < JointCount; i++)
            {
                HandJointPoseData joint = (joints != null && i < joints.Length && i < count)
                    ? joints[i]
                    : HandJointPoseData.Identity;

                buffer[StatusTableOffset + i] = joint.statusFlags;

                int poseOffset = JointPoseOffset + (i * 28);
                WriteSingleLE(buffer, poseOffset, joint.px);
                WriteSingleLE(buffer, poseOffset + 4, joint.py);
                WriteSingleLE(buffer, poseOffset + 8, joint.pz);
                WriteSingleLE(buffer, poseOffset + 12, joint.rx);
                WriteSingleLE(buffer, poseOffset + 16, joint.ry);
                WriteSingleLE(buffer, poseOffset + 20, joint.rz);
                WriteSingleLE(buffer, poseOffset + 24, joint.rw);
            }

            return PacketSize;
        }

        public static bool TryParsePacket(byte[] buffer, int length, out HandFrameData frame)
        {
            frame = HandFrameData.CreateDefault(HandSide.Left);
            if (buffer == null || length < PacketSize || buffer.Length < PacketSize)
                return false;

            if (buffer[0] != MagicBytes[0] ||
                buffer[1] != MagicBytes[1] ||
                buffer[2] != MagicBytes[2] ||
                buffer[3] != MagicBytes[3])
            {
                return false;
            }

            if (buffer[4] != ProtocolVersion)
                return false;

            byte side = buffer[5];
            if (side > (byte)HandSide.Right)
                return false;

            byte count = buffer[24];
            if (count == 0 || count > JointCount)
                return false;

            frame.handSide = side;
            frame.sequence = ReadUInt32LE(buffer, 6);
            frame.timestamp = ReadDoubleLE(buffer, 10);
            frame.flags = buffer[18];
            frame.controlFlags = buffer[19];
            frame.handScale = ReadSingleLE(buffer, 20);
            frame.jointCount = count;

            frame.headPx = ReadSingleLE(buffer, 25);
            frame.headPy = ReadSingleLE(buffer, 29);
            frame.headPz = ReadSingleLE(buffer, 33);
            frame.headRx = ReadSingleLE(buffer, 37);
            frame.headRy = ReadSingleLE(buffer, 41);
            frame.headRz = ReadSingleLE(buffer, 45);
            frame.headRw = ReadSingleLE(buffer, 49);

            for (int i = 0; i < JointCount; i++)
            {
                int poseOffset = JointPoseOffset + (i * 28);
                frame.joints[i] = new HandJointPoseData
                {
                    statusFlags = buffer[StatusTableOffset + i],
                    px = ReadSingleLE(buffer, poseOffset),
                    py = ReadSingleLE(buffer, poseOffset + 4),
                    pz = ReadSingleLE(buffer, poseOffset + 8),
                    rx = ReadSingleLE(buffer, poseOffset + 12),
                    ry = ReadSingleLE(buffer, poseOffset + 16),
                    rz = ReadSingleLE(buffer, poseOffset + 20),
                    rw = ReadSingleLE(buffer, poseOffset + 24)
                };
            }

            return true;
        }

        private static void WriteUInt32LE(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value & 0xFFu);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFFu);
            buffer[offset + 2] = (byte)((value >> 16) & 0xFFu);
            buffer[offset + 3] = (byte)((value >> 24) & 0xFFu);
        }

        private static uint ReadUInt32LE(byte[] buffer, int offset)
        {
            return (uint)(buffer[offset]
                | (buffer[offset + 1] << 8)
                | (buffer[offset + 2] << 16)
                | (buffer[offset + 3] << 24));
        }

        private static void WriteSingleLE(byte[] buffer, int offset, float value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            if (!BitConverter.IsLittleEndian)
                Array.Reverse(bytes);
            Buffer.BlockCopy(bytes, 0, buffer, offset, 4);
        }

        private static float ReadSingleLE(byte[] buffer, int offset)
        {
            if (BitConverter.IsLittleEndian)
                return BitConverter.ToSingle(buffer, offset);

            byte[] tmp = { buffer[offset + 3], buffer[offset + 2], buffer[offset + 1], buffer[offset] };
            return BitConverter.ToSingle(tmp, 0);
        }

        private static void WriteDoubleLE(byte[] buffer, int offset, double value)
        {
            long bits = BitConverter.DoubleToInt64Bits(value);
            for (int i = 0; i < 8; i++)
                buffer[offset + i] = (byte)((bits >> (i * 8)) & 0xFFL);
        }

        private static double ReadDoubleLE(byte[] buffer, int offset)
        {
            long bits = 0L;
            for (int i = 0; i < 8; i++)
                bits |= ((long)buffer[offset + i]) << (i * 8);
            return BitConverter.Int64BitsToDouble(bits);
        }
    }
}
