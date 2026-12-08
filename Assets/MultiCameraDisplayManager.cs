using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Networking;

public class MultiCameraDisplayManager : MonoBehaviour
{
    [Serializable]
    private class CameraStreamInfo
    {
        public string id;
        public string name;
        public string topic;
        public string state;
        public float capture_fps;
        public float webrtc_send_fps;
    }

    [Serializable]
    private class CameraStatusResponse
    {
        public string state;
        public bool enabled;
        public CameraStreamInfo[] streams;
    }

    [Header("自动发现")]
    public UdpPoseSender poseSender;
    public CameraFrameViewer templateViewer;
    public int serverPort = 7876;
    [Range(1f, 15f)] public float discoveryIntervalSeconds = 3f;

    [Header("多窗口布局")]
    [Range(1, 3)] public int maximumColumns = 2;
    [Min(180f)] public float multiCameraPanelHeight = 260f;
    [Min(0f)] public float horizontalGap = 36f;
    [Min(0f)] public float verticalGap = 36f;

    private readonly Dictionary<string, CameraFrameViewer> viewers =
        new Dictionary<string, CameraFrameViewer>();
    private readonly Dictionary<string, bool> requestedVisibility =
        new Dictionary<string, bool>();
    private readonly HashSet<string> manualVisibilityOverrides = new HashSet<string>();
    private readonly HashSet<string> autoOpenedStreams = new HashSet<string>();
    private readonly List<string> streamOrder = new List<string>();
    private Coroutine discoveryCoroutine;
    private string configuredServerIp = string.Empty;
    private bool allVisible;
    private bool userSetAllVisibility;
    private bool initialVisibilityApplied;
    private bool hasDiscoveredCameraStatus;
    private bool cameraProjectionDisabled;
    private bool hasLayoutCenter;
    private Vector2 layoutCenter;
    private string[] cachedStreamIds = Array.Empty<string>();
    private bool streamIdsDirty = true;

    public bool HasDiscoveredCameraStatus => hasDiscoveredCameraStatus;
    public bool IsCameraProjectionDisabled => hasDiscoveredCameraStatus && cameraProjectionDisabled;
    public int CameraCount => viewers.Count;
    public int ConnectedCount => viewers.Values.Count(viewer =>
        viewer != null && viewer.IsVideoConnected);
    public bool AllVisible => viewers.Count > 0 && viewers.Values.All(viewer =>
        viewer != null && viewer.IsWindowVisible);
    public string[] StreamIds
    {
        get
        {
            if (streamIdsDirty)
            {
                RebuildStreamIdsCache();
            }
            else
            {
                for (int i = 0; i < cachedStreamIds.Length; i++)
                {
                    if (!viewers.TryGetValue(cachedStreamIds[i], out CameraFrameViewer v) || v == null)
                    {
                        RebuildStreamIdsCache();
                        break;
                    }
                }
            }
            return cachedStreamIds;
        }
    }

    private void RebuildStreamIdsCache()
    {
        cachedStreamIds = streamOrder
            .Where(id => viewers.ContainsKey(id) && viewers[id] != null)
            .ToArray();
        streamIdsDirty = false;
    }
    public float AverageVideoFps
    {
        get
        {
            float[] active = viewers.Values
                .Where(viewer => viewer != null && viewer.DisplayedVideoFps > 0f)
                .Select(viewer => viewer.DisplayedVideoFps)
                .ToArray();
            return active.Length > 0 ? active.Average() : 0f;
        }
    }

    public string FpsSummary => string.Join(" / ", viewers.Values
        .Where(viewer => viewer != null)
        .Select(viewer => viewer.DisplayedVideoFps > 0f
            ? viewer.DisplayedVideoFps.ToString("F0")
            : "--"));

    public void Configure(CameraFrameViewer template, UdpPoseSender sender)
    {
        if (templateViewer != null && templateViewer != template)
            DetachViewer(templateViewer);
        templateViewer = template;
        poseSender = sender;
        if (templateViewer != null)
        {
            if (isActiveAndEnabled)
                AttachViewer(templateViewer);
            if (viewers.Count == 0 && !hasDiscoveredCameraStatus && !cameraProjectionDisabled)
            {
                viewers[templateViewer.StreamId] = templateViewer;
                streamIdsDirty = true;
            }
        }
        ApplyInitialHiddenState();
    }

    private void Awake()
    {
        if (poseSender == null)
            poseSender = FindObjectOfType<UdpPoseSender>(true);
        if (templateViewer == null)
            templateViewer = FindObjectOfType<CameraFrameViewer>(true);
        if (templateViewer != null && viewers.Count == 0 &&
            !hasDiscoveredCameraStatus && !cameraProjectionDisabled)
        {
            viewers[templateViewer.StreamId] = templateViewer;
            streamIdsDirty = true;
        }
        ApplyInitialHiddenState();
    }

    private void OnEnable()
    {
        InterfaceLayoutResetService.ResetCompleted += OnInterfaceReset;
        AttachViewer(templateViewer);
        foreach (CameraFrameViewer viewer in viewers.Values)
            AttachViewer(viewer);
        discoveryCoroutine = StartCoroutine(DiscoveryLoop());
    }

    private void OnDisable()
    {
        InterfaceLayoutResetService.ResetCompleted -= OnInterfaceReset;
        DetachViewer(templateViewer);
        foreach (CameraFrameViewer viewer in viewers.Values)
            DetachViewer(viewer);
        if (discoveryCoroutine != null)
            StopCoroutine(discoveryCoroutine);
        discoveryCoroutine = null;
    }

    private void AttachViewer(CameraFrameViewer viewer)
    {
        if (viewer == null)
            return;
        viewer.StreamDisabledByServer -= OnViewerDisabledByServer;
        viewer.StreamDisabledByServer += OnViewerDisabledByServer;
    }

    private void DetachViewer(CameraFrameViewer viewer)
    {
        if (viewer == null)
            return;
        viewer.StreamDisabledByServer -= OnViewerDisabledByServer;
    }

    private void OnViewerDisabledByServer(string streamId, string reason)
    {
        if (string.Equals(reason, "disabled", StringComparison.OrdinalIgnoreCase))
        {
            string serverIp = poseSender != null
                ? poseSender.ReceiverIpAddress
                : configuredServerIp;
            ApplyDisabledStreams(serverIp ?? string.Empty);
            return;
        }

        if (!string.IsNullOrEmpty(streamId))
        {
            requestedVisibility[streamId] = false;
            manualVisibilityOverrides.Add(streamId);
        }
        allVisible = AllVisible;
    }

    public void SetAllVisible(bool visible)
    {
        if (visible && (IsCameraProjectionDisabled || viewers.Count == 0))
            return;
        allVisible = visible;
        userSetAllVisibility = true;
        foreach (KeyValuePair<string, CameraFrameViewer> pair in viewers)
        {
            manualVisibilityOverrides.Add(pair.Key);
            requestedVisibility[pair.Key] = visible;
            if (pair.Value != null)
                pair.Value.SetWindowVisible(visible);
        }
    }

    public void ToggleAllVisible()
    {
        SetAllVisible(!AllVisible);
    }

    public void ToggleStream(string streamId)
    {
        SetStreamVisible(streamId, !IsStreamVisible(streamId));
    }

    public void SetStreamVisible(string streamId, bool visible)
    {
        if (string.IsNullOrEmpty(streamId))
            return;
        if (visible && IsCameraProjectionDisabled)
            return;

        requestedVisibility[streamId] = visible;
        manualVisibilityOverrides.Add(streamId);
        if (viewers.TryGetValue(streamId, out CameraFrameViewer viewer) &&
            viewer != null)
        {
            viewer.SetWindowVisible(visible);
        }

        allVisible = AllVisible;
    }

    private void ApplyInitialHiddenState()
    {
        if (initialVisibilityApplied || templateViewer == null)
            return;
        initialVisibilityApplied = true;
        requestedVisibility[templateViewer.StreamId] = false;
        templateViewer.SetWindowVisible(false);
    }

    public bool IsStreamVisible(string streamId)
    {
        return viewers.TryGetValue(streamId, out CameraFrameViewer viewer) &&
               viewer != null && viewer.IsWindowVisible;
    }

    public bool IsStreamConnected(string streamId)
    {
        return viewers.TryGetValue(streamId, out CameraFrameViewer viewer) &&
               viewer != null && viewer.IsVideoConnected;
    }

    public float GetStreamFps(string streamId)
    {
        return viewers.TryGetValue(streamId, out CameraFrameViewer viewer) &&
               viewer != null ? viewer.DisplayedVideoFps : 0f;
    }

    public string GetStreamDisplayName(string streamId)
    {
        return viewers.TryGetValue(streamId, out CameraFrameViewer viewer) &&
               viewer != null && !string.IsNullOrEmpty(viewer.StreamDisplayName)
            ? viewer.StreamDisplayName
            : streamId;
    }

    private IEnumerator DiscoveryLoop()
    {
        var waitHalf = new WaitForSecondsRealtime(0.5f);
        float cachedInterval = -1f;
        WaitForSecondsRealtime waitInterval = null;

        while (true)
        {
            if (poseSender == null)
                poseSender = FindObjectOfType<UdpPoseSender>(true);

            string serverIp = poseSender != null
                ? poseSender.ReceiverIpAddress
                : string.Empty;
            if (string.IsNullOrEmpty(serverIp))
            {
                configuredServerIp = string.Empty;
                hasDiscoveredCameraStatus = false;
                cameraProjectionDisabled = false;
                yield return waitHalf;
                continue;
            }

            string url = "http://" + serverIp + ":" + serverPort +
                         "/api/camera/status";
            using (UnityWebRequest request = UnityWebRequest.Get(url))
            {
                request.timeout = 5;
                yield return request.SendWebRequest();
                if (poseSender == null || poseSender.ReceiverIpAddress != serverIp)
                    continue;
                if (request.result == UnityWebRequest.Result.Success)
                {
                    string rawJson = request.downloadHandler != null
                        ? request.downloadHandler.text
                        : string.Empty;
                    CameraStatusResponse response = null;
                    try
                    {
                        response = JsonUtility.FromJson<CameraStatusResponse>(rawJson);
                    }
                    catch (Exception exception)
                    {
                        Debug.LogWarning("多相机列表解析失败: " + exception.Message);
                    }

                    if (response != null)
                    {
                        bool explicitlyDisabled = IsResponseDisabled(response, rawJson);
                        CameraStreamInfo[] activeStreams = explicitlyDisabled || response.streams == null
                            ? Array.Empty<CameraStreamInfo>()
                            : response.streams.Where(IsStreamEnabled).ToArray();
                        if (!explicitlyDisabled && activeStreams.Length > 0)
                        {
                            Debug.Log("[Multi Camera] discovered: " + string.Join(", ",
                                activeStreams.Select(stream => stream.id)));
                            bool serverChanged = configuredServerIp != serverIp || cameraProjectionDisabled;
                            configuredServerIp = serverIp;
                            hasDiscoveredCameraStatus = true;
                            cameraProjectionDisabled = false;
                            ApplyStreams(activeStreams, serverChanged);
                        }
                        else
                        {
                            ApplyDisabledStreams(serverIp);
                        }
                    }
                }
                else
                {
                    string reasonHeader = (request.GetResponseHeader("X-Camera-Reason") ?? string.Empty).Trim();
                    if (string.Equals(reasonHeader, "disabled", StringComparison.OrdinalIgnoreCase))
                        ApplyDisabledStreams(serverIp);
                }
            }

            if (waitInterval == null || !Mathf.Approximately(cachedInterval, discoveryIntervalSeconds))
            {
                cachedInterval = discoveryIntervalSeconds;
                waitInterval = new WaitForSecondsRealtime(cachedInterval);
            }
            yield return waitInterval;
        }
    }

    private static bool IsStreamEnabled(CameraStreamInfo stream)
    {
        return stream != null &&
               !string.IsNullOrEmpty(stream.id) &&
               !string.Equals(stream.state, "disabled", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsResponseDisabled(CameraStatusResponse response, string rawJson)
    {
        if (response == null)
            return false;
        if (string.Equals(response.state, "disabled", StringComparison.OrdinalIgnoreCase))
            return true;
        return HasTopLevelJsonProperty(rawJson, "enabled") && !response.enabled;
    }

    private static bool HasTopLevelJsonProperty(string json, string propertyName)
    {
        if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(propertyName))
            return false;

        int depth = 0;
        bool inString = false;
        bool escaped = false;
        for (int index = 0; index < json.Length; index++)
        {
            char c = json[index];
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (c == '\\')
                    escaped = true;
                else if (c == '"')
                    inString = false;
                continue;
            }

            if (c == '{' || c == '[')
            {
                depth++;
            }
            else if (c == '}' || c == ']')
            {
                depth--;
            }
            else if (c == '"')
            {
                if (depth == 1)
                {
                    int start = index + 1;
                    int end = start;
                    bool keyEscaped = false;
                    while (end < json.Length)
                    {
                        char keyChar = json[end];
                        if (keyEscaped)
                            keyEscaped = false;
                        else if (keyChar == '\\')
                            keyEscaped = true;
                        else if (keyChar == '"')
                            break;
                        end++;
                    }

                    int colon = end + 1;
                    while (colon < json.Length && char.IsWhiteSpace(json[colon]))
                        colon++;

                    if (end < json.Length &&
                        colon < json.Length &&
                        json[colon] == ':' &&
                        end - start == propertyName.Length &&
                        string.Compare(json, start, propertyName, 0, propertyName.Length, StringComparison.Ordinal) == 0)
                    {
                        return true;
                    }

                    index = end;
                }
                else
                {
                    inString = true;
                }
            }
        }

        return false;
    }

    private void ApplyDisabledStreams(string serverIp)
    {
        bool changed = !hasDiscoveredCameraStatus ||
            !cameraProjectionDisabled ||
            configuredServerIp != serverIp ||
            viewers.Count > 0 ||
            streamOrder.Count > 0 ||
            (templateViewer != null && templateViewer.IsWindowVisible);
        configuredServerIp = serverIp;
        hasDiscoveredCameraStatus = true;
        cameraProjectionDisabled = true;
        if (!changed)
            return;

        Debug.Log("[Multi Camera] camera projection disabled on " + serverIp);
        foreach (KeyValuePair<string, CameraFrameViewer> pair in viewers)
        {
            if (pair.Value == null || pair.Value == templateViewer)
                continue;
            DetachViewer(pair.Value);
            pair.Value.ResetDisabledState();
            RectTransform oldPanel = ResolvePanel(pair.Value);
            if (oldPanel != null)
                Destroy(oldPanel.gameObject);
        }
        if (templateViewer != null)
            templateViewer.ResetDisabledState();

        viewers.Clear();
        streamOrder.Clear();
        streamIdsDirty = true;
        requestedVisibility.Clear();
        manualVisibilityOverrides.Clear();
        autoOpenedStreams.Clear();
        allVisible = false;
        userSetAllVisibility = false;
    }

    private void ApplyStreams(CameraStreamInfo[] streams, bool forceRestart)
    {
        if (templateViewer == null)
            return;

        CameraStreamInfo[] validStreams = streams
            .Where(IsStreamEnabled)
            .GroupBy(stream => stream.id)
            .Select(group => group.First())
            .ToArray();
        if (validStreams.Length == 0)
            return;

        RectTransform templatePanel = ResolvePanel(templateViewer);
        if (templatePanel == null)
            return;

        if (!hasLayoutCenter)
        {
            layoutCenter = templatePanel.anchoredPosition;
            hasLayoutCenter = true;
        }

        string[] incomingIds = validStreams.Select(stream => stream.id).ToArray();
        bool streamSetChanged = streamOrder.Count != incomingIds.Length ||
            !streamOrder.SequenceEqual(incomingIds);

        // Never deactivate the template while rebuilding the grid.
        // CameraFrameViewer.OnDisable closes its peer and can stop the shared
        // WebRTC.Update coroutine that all camera windows depend on.

        var next = new Dictionary<string, CameraFrameViewer>();
        for (int index = 0; index < validStreams.Length; index++)
        {
            CameraStreamInfo stream = validStreams[index];
            CameraFrameViewer viewer;
            if (index == 0)
            {
                viewer = templateViewer;
            }
            else if (!viewers.TryGetValue(stream.id, out viewer) || viewer == null ||
                     viewer == templateViewer)
            {
                GameObject clone = Instantiate(
                    templatePanel.gameObject,
                    templatePanel.parent,
                    false);
                clone.name = "VideoPanel_" + stream.id;
                viewer = clone.GetComponentInChildren<CameraFrameViewer>(true);
            }

            if (viewer == null)
                continue;

            if (validStreams.Length > 1)
            {
                viewer.SetDefaultVideoPanelHeight(multiCameraPanelHeight);
            }
            else if (!viewer.HasUserPanelSizeOverride)
            {
                viewer.useNativeResolution = true;
            }
            viewer.ConfigureStream(
                stream.id,
                string.IsNullOrEmpty(stream.name) ? stream.id : stream.name,
                "/offer/" + stream.id);
            AttachViewer(viewer);
            next[stream.id] = viewer;
        }

        foreach (KeyValuePair<string, CameraFrameViewer> pair in viewers)
        {
            if (pair.Value != null && pair.Value != templateViewer &&
                !next.ContainsValue(pair.Value))
            {
                DetachViewer(pair.Value);
                pair.Value.SetWindowVisible(false);
                RectTransform oldPanel = ResolvePanel(pair.Value);
                if (oldPanel != null)
                    Destroy(oldPanel.gameObject);
            }
        }

        viewers.Clear();
        foreach (KeyValuePair<string, CameraFrameViewer> pair in next)
            viewers[pair.Key] = pair.Value;

        streamOrder.Clear();
        streamOrder.AddRange(incomingIds.Where(id => viewers.ContainsKey(id)));
        streamIdsDirty = true;

        if (streamSetChanged)
            LayoutPanels(layoutCenter);

        foreach (KeyValuePair<string, CameraFrameViewer> pair in viewers)
        {
            CameraFrameViewer viewer = pair.Value;
            if (!requestedVisibility.TryGetValue(pair.Key, out bool visible))
            {
                visible = userSetAllVisibility && allVisible;
                requestedVisibility[pair.Key] = visible;
            }

            CameraStreamInfo stream = validStreams.FirstOrDefault(item =>
                item.id == pair.Key);
            bool hasActualFrames = stream != null && stream.capture_fps > 0.2f;
            if (!manualVisibilityOverrides.Contains(pair.Key) &&
                !autoOpenedStreams.Contains(pair.Key) && hasActualFrames)
            {
                // On a fresh app launch the camera panels remain hidden.  A
                // stream is opened once only after the middleware reports
                // actual captured frames, not merely a running service.
                visible = true;
                requestedVisibility[pair.Key] = true;
                autoOpenedStreams.Add(pair.Key);
            }
            viewer.SetWindowVisible(visible);
            if (forceRestart && visible)
                viewer.RestartConnection();
        }

        allVisible = AllVisible;
    }

    private void OnInterfaceReset(string source, int resetCount)
    {
        if (viewers.Count == 0)
            return;

        // GripDraggablePanel has already restored the dashboard and camera
        // group to the visible area. Preserve that larger reset scale and only
        // re-apply the stable 2x2 camera grid around its current centre.
        Vector2 sum = Vector2.zero;
        int count = 0;
        foreach (CameraFrameViewer viewer in viewers.Values)
        {
            RectTransform panel = ResolvePanel(viewer);
            if (panel == null)
                continue;
            sum += panel.anchoredPosition;
            count++;
        }

        if (count == 0)
            return;

        layoutCenter = sum / count;
        hasLayoutCenter = true;
        // ResetAllPanels already placed the cameras in a fitted 2x2 grid. Do
        // not immediately overwrite those scaled positions with the normal
        // unscaled discovery layout.
    }

    private void LayoutPanels(Vector2 center)
    {
        CameraFrameViewer[] ordered = streamOrder
            .Where(id => viewers.ContainsKey(id) && viewers[id] != null)
            .Select(id => viewers[id])
            .ToArray();
        if (ordered.Length == 0)
            return;

        int columns = Mathf.Min(maximumColumns, ordered.Length);
        int rows = Mathf.CeilToInt((float)ordered.Length / columns);
        float panelWidth = multiCameraPanelHeight * (16f / 9f) + 24f;
        float panelHeight = multiCameraPanelHeight + 88f;

        for (int index = 0; index < ordered.Length; index++)
        {
            int row = index / columns;
            int column = index % columns;
            int itemsInRow = Mathf.Min(columns, ordered.Length - row * columns);
            float x = center.x +
                (column - (itemsInRow - 1) * 0.5f) * (panelWidth + horizontalGap);
            float y = center.y +
                ((rows - 1) * 0.5f - row) * (panelHeight + verticalGap);

            CameraFrameViewer viewer = ordered[index];
            viewer.ApplyLayoutNow();
            RectTransform panel = ResolvePanel(viewer);
            if (panel != null)
                panel.anchoredPosition = new Vector2(x, y);
        }
    }

    private static RectTransform ResolvePanel(CameraFrameViewer viewer)
    {
        if (viewer == null)
            return null;
        if (viewer.videoPanel != null)
            return viewer.videoPanel;
        if (viewer.targetImage != null)
            return viewer.targetImage.rectTransform.parent as RectTransform;
        return null;
    }
}
