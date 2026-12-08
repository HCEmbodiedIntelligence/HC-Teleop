using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.UI;

namespace HcTeleop.HandTracking
{
    /// <summary>
    /// Renders smoothed hand-tracking aim rays with pinch-freeze cursor stabilization,
    /// world-space hit dot feedback, and dispatches UGUI hover/click events to World Space
    /// canvases (supporting both XRI TrackedDeviceGraphicRaycaster and standard GraphicRaycaster).
    /// </summary>
    public class HandRayUiInteractor : MonoBehaviour
    {
        private const float MaxRayDistance = 6f;
        private const float PinchClickCooldown = 0.2f;
        private const float PinchFreezeStrengthThreshold = 0.45f;
        private const float PinchFreezeCutoffScale = 0.25f;
        private const int LeftPointerId = 201;
        private const int RightPointerId = 202;

        private sealed class HandPointerState
        {
            public int pointerId;
            public LineRenderer line;
            public Material lineMaterial;
            public GameObject cursorDot;
            public MeshRenderer cursorRenderer;
            public Material cursorMaterial;
            public GameObject hoveredObject;
            public GameObject pressedObject;
            public GameObject pressedClickHandler;
            public bool wasPinching;
            public float lastClickTime;
            public TrackedDeviceEventData eventData;
            public readonly List<Vector3> rayPoints = new List<Vector3>(2);

            public readonly OneEuroScalarFilter ox = new OneEuroScalarFilter(1.6f, 4.0f);
            public readonly OneEuroScalarFilter oy = new OneEuroScalarFilter(1.6f, 4.0f);
            public readonly OneEuroScalarFilter oz = new OneEuroScalarFilter(1.6f, 4.0f);
            public readonly OneEuroScalarFilter dx = new OneEuroScalarFilter(1.4f, 3.5f);
            public readonly OneEuroScalarFilter dy = new OneEuroScalarFilter(1.4f, 3.5f);
            public readonly OneEuroScalarFilter dz = new OneEuroScalarFilter(1.4f, 3.5f);

            public void ResetRayFilter()
            {
                ox.Reset();
                oy.Reset();
                oz.Reset();
                dx.Reset();
                dy.Reset();
                dz.Reset();
            }

            public Ray FilterRay(Ray rawRay, float dt, bool freezeStabilize)
            {
                float scale = freezeStabilize ? PinchFreezeCutoffScale : 1f;
                Vector3 origin = new Vector3(
                    ox.FilterWithCutoffScale(rawRay.origin.x, dt, scale),
                    oy.FilterWithCutoffScale(rawRay.origin.y, dt, scale),
                    oz.FilterWithCutoffScale(rawRay.origin.z, dt, scale));

                Vector3 rawDir = rawRay.direction.normalized;
                Vector3 dir = new Vector3(
                    dx.FilterWithCutoffScale(rawDir.x, dt, scale),
                    dy.FilterWithCutoffScale(rawDir.y, dt, scale),
                    dz.FilterWithCutoffScale(rawDir.z, dt, scale));

                if (dir.sqrMagnitude < 1e-6f)
                    dir = rawDir;
                else
                    dir.Normalize();

                return new Ray(origin, dir);
            }
        }

        private HandPointerState leftState;
        private HandPointerState rightState;
        private readonly List<RaycastResult> raycastResults = new List<RaycastResult>(16);
        private Canvas[] cachedCanvases;
        private float canvasCacheTimer;

        private void Awake()
        {
            EnsureStates();
        }

        public void Tick(HandJointUdpSender handSender, bool handModeActive, bool interfaceVisible)
        {
            EnsureStates();
            bool shouldInteract = handModeActive && interfaceVisible && handSender != null;

            if (!shouldInteract)
            {
                ClearPointerState(leftState);
                ClearPointerState(rightState);
                return;
            }

            canvasCacheTimer -= Time.unscaledDeltaTime;
            if (cachedCanvases == null || canvasCacheTimer <= 0f)
            {
                cachedCanvases = FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                canvasCacheTimer = 1f;
            }

            UpdateHandPointer(
                leftState,
                handSender.LeftHandTracked && handSender.LeftAimValid,
                handSender.LeftAimRayWorld,
                handSender.LeftPinching,
                handSender.LeftPinchStrength);

            UpdateHandPointer(
                rightState,
                handSender.RightHandTracked && handSender.RightAimValid,
                handSender.RightAimRayWorld,
                handSender.RightPinching,
                handSender.RightPinchStrength);
        }

        private void EnsureStates()
        {
            if (leftState == null)
                leftState = CreatePointerState("HandRayVisual_Left", LeftPointerId);
            if (rightState == null)
                rightState = CreatePointerState("HandRayVisual_Right", RightPointerId);
        }

        private HandPointerState CreatePointerState(string objectName, int pointerId)
        {
            GameObject go = new GameObject(objectName);
            go.transform.SetParent(transform, false);

            LineRenderer line = go.AddComponent<LineRenderer>();
            line.useWorldSpace = true;
            line.positionCount = 2;
            line.startWidth = 0.0035f;
            line.endWidth = 0.0015f;
            line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            line.receiveShadows = false;
            line.enabled = false;

            Shader lineShader = Shader.Find("Sprites/Default");
            Material lineMat = lineShader != null ? new Material(lineShader) : null;
            if (lineMat != null)
                line.sharedMaterial = lineMat;

            GameObject dot = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            dot.name = objectName + "_Cursor";
            dot.transform.SetParent(go.transform, false);
            Collider dotCol = dot.GetComponent<Collider>();
            if (dotCol != null)
                DestroyCompat(dotCol);

            dot.transform.localScale = Vector3.one * 0.009f;
            MeshRenderer dotRenderer = dot.GetComponent<MeshRenderer>();
            Shader cursorShader = Shader.Find("Unlit/Color");
            if (cursorShader == null)
                cursorShader = Shader.Find("Sprites/Default");
            Material cursorMat = cursorShader != null ? new Material(cursorShader) : null;
            if (dotRenderer != null)
            {
                dotRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                dotRenderer.receiveShadows = false;
                if (cursorMat != null)
                    dotRenderer.sharedMaterial = cursorMat;
            }
            dot.SetActive(false);

            return new HandPointerState
            {
                pointerId = pointerId,
                line = line,
                lineMaterial = lineMat,
                cursorDot = dot,
                cursorRenderer = dotRenderer,
                cursorMaterial = cursorMat
            };
        }

        private void UpdateHandPointer(
            HandPointerState state,
            bool rayValid,
            Ray rawAimRay,
            bool pinching,
            float pinchStrength)
        {
            if (!rayValid || rawAimRay.direction.sqrMagnitude < 0.0001f)
            {
                ClearPointerState(state);
                return;
            }

            float dt = Time.unscaledDeltaTime > 1e-4f ? Time.unscaledDeltaTime : (1f / 60f);
            bool isDraggingPanel = GripDraggablePanel.IsExternalRayDragging(state.pointerId);
            bool freezeStabilize = !isDraggingPanel && (pinching || pinchStrength >= PinchFreezeStrengthThreshold);
            Ray aimRay = state.FilterRay(rawAimRay, dt, freezeStabilize);

            if (isDraggingPanel)
            {
                if (pinching && GripDraggablePanel.UpdateExternalRayDrag(state.pointerId, aimRay, out Vector3 dragHitPoint))
                {
                    Color dragColor = new Color(0.06f, 0.94f, 0.54f, 0.96f);
                    UpdateRayAndCursorVisual(state, aimRay, dragHitPoint, true, true, dragColor);
                    state.wasPinching = true;
                    return;
                }

                GripDraggablePanel.EndExternalRayDrag(state.pointerId);
                isDraggingPanel = false;
            }

            EventSystem eventSystem = EventSystem.current;
            if (state.eventData == null && eventSystem != null)
                state.eventData = new TrackedDeviceEventData(eventSystem);

            state.rayPoints.Clear();
            state.rayPoints.Add(aimRay.origin);
            state.rayPoints.Add(aimRay.GetPoint(MaxRayDistance));

            GameObject hitObject = null;
            Vector3 hitPointWorld = state.rayPoints[1];
            bool hitUi = false;

            if (eventSystem != null && state.eventData != null)
            {
                state.eventData.Reset();
                state.eventData.pointerId = state.pointerId;
                state.eventData.rayPoints = state.rayPoints;
                state.eventData.layerMask = ~0;

                raycastResults.Clear();
                eventSystem.RaycastAll(state.eventData, raycastResults);
                for (int i = 0; i < raycastResults.Count; i++)
                {
                    RaycastResult r = raycastResults[i];
                    if (r.gameObject == null)
                        continue;

                    hitObject = r.gameObject;
                    state.eventData.pointerCurrentRaycast = r;
                    state.eventData.position = r.screenPosition;
                    hitPointWorld = r.worldPosition != Vector3.zero
                        ? r.worldPosition
                        : aimRay.GetPoint(r.distance > 0f ? r.distance : MaxRayDistance);
                    hitUi = true;
                    break;
                }

                if (!hitUi)
                    hitUi = TryRaycastWorldCanvases(aimRay, state.eventData, out hitPointWorld, out hitObject);
            }

            Color rayColor = pinching
                ? new Color(0.06f, 0.94f, 0.54f, 0.96f)
                : (hitUi ? new Color(0.28f, 0.78f, 1.0f, 0.92f) : new Color(0.75f, 0.85f, 1.0f, 0.45f));

            UpdateRayAndCursorVisual(state, aimRay, hitPointWorld, hitUi, pinching, rayColor);

            if (pinching && !state.wasPinching)
            {
                GameObject clickHandler = hitObject != null
                    ? ExecuteEvents.GetEventHandler<IPointerClickHandler>(hitObject)
                    : null;

                if (clickHandler == null && GripDraggablePanel.TryBeginExternalRayDrag(state.pointerId, aimRay))
                {
                    state.pressedObject = null;
                    state.pressedClickHandler = null;
                    state.wasPinching = true;
                    return;
                }
            }

            if (eventSystem == null || state.eventData == null)
            {
                state.wasPinching = pinching;
                return;
            }

            if (hitObject != state.hoveredObject)
            {
                if (state.hoveredObject != null)
                    ExecuteEvents.ExecuteHierarchy(state.hoveredObject, state.eventData, ExecuteEvents.pointerExitHandler);

                state.hoveredObject = hitObject;
                if (state.hoveredObject != null)
                    ExecuteEvents.ExecuteHierarchy(state.hoveredObject, state.eventData, ExecuteEvents.pointerEnterHandler);
            }

            if (pinching && !state.wasPinching)
            {
                if (state.hoveredObject != null)
                {
                    state.eventData.pressPosition = state.eventData.position;
                    state.eventData.pointerPressRaycast = state.eventData.pointerCurrentRaycast;
                    state.pressedObject = ExecuteEvents.ExecuteHierarchy(
                        state.hoveredObject,
                        state.eventData,
                        ExecuteEvents.pointerDownHandler);
                    state.pressedClickHandler = ExecuteEvents.GetEventHandler<IPointerClickHandler>(state.hoveredObject);
                }
            }
            else if (!pinching && state.wasPinching)
            {
                if (state.pressedObject != null)
                    ExecuteEvents.ExecuteHierarchy(state.pressedObject, state.eventData, ExecuteEvents.pointerUpHandler);

                GameObject clickHandler = state.hoveredObject != null
                    ? ExecuteEvents.GetEventHandler<IPointerClickHandler>(state.hoveredObject)
                    : null;
                if (clickHandler != null &&
                    clickHandler == state.pressedClickHandler &&
                    Time.unscaledTime - state.lastClickTime >= PinchClickCooldown)
                {
                    ExecuteEvents.Execute(clickHandler, state.eventData, ExecuteEvents.pointerClickHandler);
                    state.lastClickTime = Time.unscaledTime;
                }

                state.pressedObject = null;
                state.pressedClickHandler = null;
            }

            state.wasPinching = pinching;
        }

        private static void UpdateRayAndCursorVisual(
            HandPointerState state,
            Ray aimRay,
            Vector3 hitPointWorld,
            bool hitUi,
            bool pinching,
            Color rayColor)
        {
            if (state.line != null)
            {
                state.line.enabled = true;
                state.line.SetPosition(0, aimRay.origin);
                state.line.SetPosition(1, hitPointWorld);
                state.line.startColor = rayColor;
                state.line.endColor = new Color(rayColor.r, rayColor.g, rayColor.b, rayColor.a * 0.65f);
            }

            if (state.cursorDot != null)
            {
                state.cursorDot.SetActive(hitUi);
                if (hitUi)
                {
                    state.cursorDot.transform.position = hitPointWorld - (aimRay.direction * 0.004f);
                    state.cursorDot.transform.localScale = Vector3.one * (pinching ? 0.0065f : 0.0090f);
                    if (state.cursorMaterial != null)
                        state.cursorMaterial.color = rayColor;
                }
            }
        }

        private bool TryRaycastWorldCanvases(
            Ray aimRay,
            PointerEventData eventData,
            out Vector3 bestHitPoint,
            out GameObject bestHitObject)
        {
            bestHitPoint = aimRay.GetPoint(MaxRayDistance);
            bestHitObject = null;

            if (cachedCanvases == null || EventSystem.current == null || eventData == null)
                return false;

            float closestDistance = MaxRayDistance;
            Canvas bestCanvas = null;

            for (int i = 0; i < cachedCanvases.Length; i++)
            {
                Canvas canvas = cachedCanvases[i];
                if (canvas == null || !canvas.isActiveAndEnabled || canvas.renderMode != RenderMode.WorldSpace)
                    continue;

                RectTransform canvasRect = canvas.transform as RectTransform;
                if (canvasRect == null)
                    continue;

                Plane plane = new Plane(canvasRect.forward, canvasRect.position);
                if (!plane.Raycast(aimRay, out float enter) || enter <= 0.02f || enter >= closestDistance)
                    continue;

                Vector3 worldPoint = aimRay.GetPoint(enter);
                Vector3 localPoint = canvasRect.InverseTransformPoint(worldPoint);
                if (!canvasRect.rect.Contains(new Vector2(localPoint.x, localPoint.y)))
                    continue;

                closestDistance = enter;
                bestHitPoint = worldPoint;
                bestCanvas = canvas;
            }

            if (bestCanvas == null)
                return false;

            Camera cam = bestCanvas.worldCamera != null ? bestCanvas.worldCamera : Camera.main;
            if (cam == null)
                return false;

            if (Vector3.Dot(bestHitPoint - cam.transform.position, cam.transform.forward) <= 0.01f)
                return false;

            Vector2 screenPoint = RectTransformUtility.WorldToScreenPoint(cam, bestHitPoint);
            eventData.position = screenPoint;
            eventData.pointerCurrentRaycast = default;

            raycastResults.Clear();
            EventSystem.current.RaycastAll(eventData, raycastResults);
            for (int i = 0; i < raycastResults.Count; i++)
            {
                if (raycastResults[i].gameObject != null)
                {
                    bestHitObject = raycastResults[i].gameObject;
                    eventData.pointerCurrentRaycast = raycastResults[i];
                    return true;
                }
            }

            return true;
        }

        private static void ClearPointerState(HandPointerState state)
        {
            if (state == null)
                return;

            GripDraggablePanel.EndExternalRayDrag(state.pointerId);

            if (state.line != null)
                state.line.enabled = false;
            if (state.cursorDot != null)
                state.cursorDot.SetActive(false);

            if (state.hoveredObject != null && state.eventData != null)
                ExecuteEvents.ExecuteHierarchy(state.hoveredObject, state.eventData, ExecuteEvents.pointerExitHandler);

            state.hoveredObject = null;
            state.pressedObject = null;
            state.pressedClickHandler = null;
            state.wasPinching = false;
            state.ResetRayFilter();
        }

        private static void DestroyCompat(UnityEngine.Object obj)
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
            if (leftState != null)
            {
                DestroyCompat(leftState.lineMaterial);
                DestroyCompat(leftState.cursorMaterial);
            }
            if (rightState != null)
            {
                DestroyCompat(rightState.lineMaterial);
                DestroyCompat(rightState.cursorMaterial);
            }
        }
    }
}
