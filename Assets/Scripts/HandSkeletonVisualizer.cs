using System;
using UnityEngine;
#if ENABLE_PICO_XR_SDK
using ByteDance.PICO.XR;
#endif

namespace HcTeleop.HandTracking
{
    /// <summary>
    /// Renders a clean, true-position 26-joint 3D skeleton for Left/Right hands with VST optical
    /// depth alignment (display-only, never alters outgoing UDP coordinates).
    /// </summary>
    public sealed class HandSkeletonVisualizer : MonoBehaviour
    {
        private const int JointCount = HandJointUdpPacket.JointCount;
        private const int ThumbTipIndex = 5;
        private const int IndexTipIndex = 10;
        private const int WristIndex = 1;
        private const float WristAxisLength = 0.035f;

        private static readonly int[,] BoneConnections =
        {
            // Wrist & palm structure
            { 1, 0 }, { 1, 2 }, { 1, 6 }, { 1, 11 }, { 1, 16 }, { 1, 21 },
            { 6, 11 }, { 11, 16 }, { 16, 21 },
            // Thumb
            { 2, 3 }, { 3, 4 }, { 4, 5 },
            // Index
            { 6, 7 }, { 7, 8 }, { 8, 9 }, { 9, 10 },
            // Middle
            { 11, 12 }, { 12, 13 }, { 13, 14 }, { 14, 15 },
            // Ring
            { 16, 17 }, { 17, 18 }, { 18, 19 }, { 19, 20 },
            // Little
            { 21, 22 }, { 22, 23 }, { 23, 24 }, { 24, 25 }
        };

        private static readonly Color ColorJointNormal = new Color(0.05f, 0.85f, 1.00f, 1f);
        private static readonly Color ColorBoneNormal = new Color(0.75f, 0.94f, 1.00f, 0.92f);
        private static readonly Color ColorPinchActive = new Color(0.06f, 0.94f, 0.54f, 1f);
        private static readonly Color ColorFollowJoint = new Color(0.094f, 0.961f, 0.604f, 1f);
        private static readonly Color ColorFollowBone = new Color(0.502f, 0.980f, 0.776f, 0.95f);
        private static readonly Color ColorFistArmed = new Color(1.00f, 0.816f, 0.251f, 1f);
        private static readonly Color ColorHomeHolding = new Color(0.784f, 0.420f, 1.00f, 1f);
        private static readonly Color ColorLowConfidence = new Color(1.00f, 0.74f, 0.16f, 1f);

        private sealed class HandVisualRig
        {
            public GameObject root;
            public Transform[] jointTransforms;
            public MeshRenderer[] jointRenderers;
            public LineRenderer[] boneLines;
            public LineRenderer[] wristAxes;
            public readonly Vector3[] worldPositions = new Vector3[JointCount];
            public readonly Quaternion[] worldRotations = new Quaternion[JointCount];
            public readonly byte[] jointStatuses = new byte[JointCount];
        }

        private HandVisualRig leftRig;
        private HandVisualRig rightRig;
        private Material jointMaterial;
        private Material lineMaterial;
        private MaterialPropertyBlock colorPropertyBlock;
        private int colorPropertyId;

        private bool vstOffsetQueried;
        private float vstOffsetMeters;
        private Camera cachedCamera;

        private void Awake()
        {
            EnsureSharedResources();
        }

        public void UpdateHand(
            HandSide side,
            bool visible,
            bool pinching,
            bool inGraceHold,
            Transform referenceFrame,
            in HandFrameData frame,
            bool armFollowEnabled = false,
            bool fistArmed = false,
            float homeHoldProgress = 0f)
        {
            EnsureSharedResources();
            HandVisualRig rig = GetOrCreateRig(side);
            if (rig == null || rig.root == null)
                return;

            if (!visible || frame.joints == null || frame.joints.Length < JointCount)
            {
                if (rig.root.activeSelf)
                    rig.root.SetActive(false);
                return;
            }

            if (!rig.root.activeSelf)
                rig.root.SetActive(true);

            Vector3 vstDisplayOffset = ComputeVstDisplayOffset();

            for (int i = 0; i < JointCount; i++)
            {
                HandJointPoseData jp = frame.joints[i];
                Vector3 localPos = new Vector3(jp.px, jp.py, jp.pz);
                Quaternion localRot = new Quaternion(jp.rx, jp.ry, jp.rz, jp.rw);

                Vector3 worldPos = referenceFrame != null ? referenceFrame.TransformPoint(localPos) : localPos;
                Quaternion worldRot = referenceFrame != null ? referenceFrame.rotation * localRot : localRot;

                rig.worldPositions[i] = worldPos + vstDisplayOffset;
                rig.worldRotations[i] = worldRot;
                rig.jointStatuses[i] = jp.statusFlags;

                bool hasValidPos = (jp.statusFlags & (byte)HandJointStatusFlags.PositionValid) != 0;
                bool isLowConf = inGraceHold || !hasValidPos || (jp.statusFlags & (byte)HandJointStatusFlags.PositionTracked) == 0;
                bool isPinchTip = pinching && (i == ThumbTipIndex || i == IndexTipIndex);

                Transform jt = rig.jointTransforms[i];
                jt.position = rig.worldPositions[i];
                jt.rotation = worldRot;

                MeshRenderer jr = rig.jointRenderers[i];
                if (jr != null)
                {
                    jr.enabled = hasValidPos;
                    if (hasValidPos)
                    {
                        Color jc = isLowConf
                            ? ColorLowConfidence
                            : (fistArmed ? ColorFistArmed
                            : (isPinchTip ? ColorPinchActive
                            : (armFollowEnabled ? ColorFollowJoint : ColorJointNormal)));
                        if (!isLowConf && homeHoldProgress > 0.01f)
                            jc = Color.Lerp(jc, ColorHomeHolding, Mathf.Lerp(0.35f, 1f, Mathf.Clamp01(homeHoldProgress)));
                        colorPropertyBlock.SetColor(colorPropertyId, jc);
                        jr.SetPropertyBlock(colorPropertyBlock);
                    }
                }
            }

            Color boneColor = inGraceHold
                ? ColorLowConfidence
                : (fistArmed ? ColorFistArmed
                : (armFollowEnabled ? ColorFollowBone
                : (pinching ? new Color(0.50f, 0.98f, 0.78f, 0.95f) : ColorBoneNormal)));
            if (!inGraceHold && homeHoldProgress > 0.01f)
                boneColor = Color.Lerp(boneColor, ColorHomeHolding, Mathf.Lerp(0.35f, 1f, Mathf.Clamp01(homeHoldProgress)));

            int boneCount = BoneConnections.GetLength(0);
            for (int b = 0; b < boneCount; b++)
            {
                int aIdx = BoneConnections[b, 0];
                int bIdx = BoneConnections[b, 1];
                LineRenderer lr = rig.boneLines[b];
                if (lr == null)
                    continue;

                bool endsValid =
                    (rig.jointStatuses[aIdx] & (byte)HandJointStatusFlags.PositionValid) != 0 &&
                    (rig.jointStatuses[bIdx] & (byte)HandJointStatusFlags.PositionValid) != 0;

                lr.enabled = endsValid;
                if (!endsValid)
                    continue;

                lr.SetPosition(0, rig.worldPositions[aIdx]);
                lr.SetPosition(1, rig.worldPositions[bIdx]);
                Color segColor = pinching && (bIdx == ThumbTipIndex || bIdx == IndexTipIndex)
                    ? ColorPinchActive
                    : boneColor;
                lr.startColor = segColor;
                lr.endColor = segColor;
            }

            UpdateWristAxes(rig);
        }

        public void HideAll()
        {
            if (leftRig != null && leftRig.root != null)
                leftRig.root.SetActive(false);
            if (rightRig != null && rightRig.root != null)
                rightRig.root.SetActive(false);
        }

        private void UpdateWristAxes(HandVisualRig rig)
        {
            bool wristValid = (rig.jointStatuses[WristIndex] & (byte)HandJointStatusFlags.PositionValid) != 0;
            Vector3 origin = rig.worldPositions[WristIndex];
            Quaternion rot = rig.worldRotations[WristIndex];

            Vector3[] dirs =
            {
                rot * Vector3.right,
                rot * Vector3.up,
                rot * Vector3.forward
            };

            for (int i = 0; i < 3; i++)
            {
                LineRenderer axisLine = rig.wristAxes[i];
                if (axisLine == null)
                    continue;
                axisLine.enabled = wristValid;
                if (!wristValid)
                    continue;
                axisLine.SetPosition(0, origin);
                axisLine.SetPosition(1, origin + dirs[i] * WristAxisLength);
            }
        }

        private Vector3 ComputeVstDisplayOffset()
        {
            if (!vstOffsetQueried)
            {
                vstOffsetQueried = true;
                vstOffsetMeters = QueryVstModelOffset();
            }

            if (Mathf.Abs(vstOffsetMeters) < 1e-5f)
                return Vector3.zero;

            if (cachedCamera == null)
                cachedCamera = Camera.main;

            return cachedCamera != null
                ? (-cachedCamera.transform.forward * vstOffsetMeters)
                : Vector3.zero;
        }

        private static float QueryVstModelOffset()
        {
#if ENABLE_PICO_XR_SDK
            try
            {
                return PXR_Plugin.System.UPxr_VstModelOffset();
            }
            catch
            {
                return 0f;
            }
#else
            return 0f;
#endif
        }

        private void EnsureSharedResources()
        {
            if (colorPropertyBlock == null)
            {
                colorPropertyBlock = new MaterialPropertyBlock();
                colorPropertyId = Shader.PropertyToID("_Color");
            }

            if (jointMaterial == null)
            {
                Shader jointShader = Shader.Find("Unlit/Color");
                if (jointShader == null)
                    jointShader = Shader.Find("Sprites/Default");
                if (jointShader != null)
                {
                    jointMaterial = new Material(jointShader);
                    jointMaterial.color = ColorJointNormal;
                }
            }

            if (lineMaterial == null)
            {
                Shader lineShader = Shader.Find("Sprites/Default");
                if (lineShader == null)
                    lineShader = Shader.Find("Unlit/Color");
                if (lineShader != null)
                {
                    lineMaterial = new Material(lineShader);
                    lineMaterial.color = Color.white;
                }
            }
        }

        private HandVisualRig GetOrCreateRig(HandSide side)
        {
            if (side == HandSide.Left)
            {
                if (leftRig == null)
                    leftRig = CreateRig("HandSkeleton_Left");
                return leftRig;
            }

            if (rightRig == null)
                rightRig = CreateRig("HandSkeleton_Right");
            return rightRig;
        }

        private HandVisualRig CreateRig(string rigName)
        {
            GameObject root = new GameObject(rigName);
            root.transform.SetParent(transform, false);

            var rig = new HandVisualRig
            {
                root = root,
                jointTransforms = new Transform[JointCount],
                jointRenderers = new MeshRenderer[JointCount],
                boneLines = new LineRenderer[BoneConnections.GetLength(0)],
                wristAxes = new LineRenderer[3]
            };

            for (int i = 0; i < JointCount; i++)
            {
                GameObject sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                sphere.name = "Joint_" + i;
                sphere.transform.SetParent(root.transform, false);

                Collider col = sphere.GetComponent<Collider>();
                if (col != null)
                    DestroyImmediateCompat(col);

                float diameter = GetJointDiameter(i);
                sphere.transform.localScale = Vector3.one * diameter;

                MeshRenderer mr = sphere.GetComponent<MeshRenderer>();
                if (mr != null)
                {
                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    mr.receiveShadows = false;
                    if (jointMaterial != null)
                        mr.sharedMaterial = jointMaterial;
                }

                rig.jointTransforms[i] = sphere.transform;
                rig.jointRenderers[i] = mr;
            }

            for (int b = 0; b < rig.boneLines.Length; b++)
            {
                LineRenderer lr = CreateWorldLine(root.transform, "Bone_" + b, 0.0038f, 0.0032f, ColorBoneNormal);
                rig.boneLines[b] = lr;
            }

            Color[] axisColors = { Color.red, Color.green, Color.blue };
            string[] axisNames = { "WristAxis_X", "WristAxis_Y", "WristAxis_Z" };
            for (int a = 0; a < 3; a++)
                rig.wristAxes[a] = CreateWorldLine(root.transform, axisNames[a], 0.0024f, 0.0020f, axisColors[a]);

            root.SetActive(false);
            return rig;
        }

        private LineRenderer CreateWorldLine(Transform parent, string name, float startWidth, float endWidth, Color color)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            LineRenderer lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.positionCount = 2;
            lr.startWidth = startWidth;
            lr.endWidth = endWidth;
            lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            lr.receiveShadows = false;
            lr.numCapVertices = 2;
            lr.startColor = color;
            lr.endColor = color;
            if (lineMaterial != null)
                lr.sharedMaterial = lineMaterial;
            return lr;
        }

        private static float GetJointDiameter(int index)
        {
            if (index == 1) return 0.0120f; // Wrist
            if (index == 0) return 0.0100f; // Palm
            if (index == 5 || index == 10 || index == 15 || index == 20 || index == 25)
                return 0.0095f; // Fingertips
            return 0.0065f;
        }

        private static void DestroyImmediateCompat(UnityEngine.Object obj)
        {
            if (obj == null)
                return;
            if (Application.isPlaying)
                Destroy(obj);
            else
                DestroyImmediate(obj);
        }

        private void OnDestroy()
        {
            if (leftRig != null && leftRig.root != null)
                DestroyImmediateCompat(leftRig.root);
            if (rightRig != null && rightRig.root != null)
                DestroyImmediateCompat(rightRig.root);
            if (jointMaterial != null)
                DestroyImmediateCompat(jointMaterial);
            if (lineMaterial != null)
                DestroyImmediateCompat(lineMaterial);
        }
    }
}
