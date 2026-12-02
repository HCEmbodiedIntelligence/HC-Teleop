using System;
using System.Collections;
using System.Linq;
using System.Text;
using TMPro;
using Unity.WebRTC;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

public partial class CameraFrameViewer : MonoBehaviour
{
    [Serializable]
    private class SessionDescriptionJson
    {
        public string sdp;
        public string type;
        // Optional on older middleware; absent means receiver telemetry stays disabled.
        public string telemetry_session_id;
    }

    [Header("自动发现与信令")]
    public UdpPoseSender poseSender;
    public int videoPort = 7876;
    public string offerPath = "/offer";
    [Range(1f, 10f)] public float reconnectDelaySeconds = 2f;

    [Header("弱网保护")]
    [Range(0.5f, 5f)] public float weakNetworkWarningSeconds = 1.5f;
    [Range(2f, 15f)] public float stalledStreamRestartSeconds = 5f;
    [Range(2f, 20f)] public float maximumReconnectDelaySeconds = 10f;
    [Range(0f, 30f)] public float packetLossWarningPercent = 5f;

    [Header("相机流")]
    public string streamId = "main";
    public string streamDisplayName = "主相机";

    [Header("显示")]
    public RawImage targetImage;
    public TMP_Text videoStatusText;
    public AspectRatioFitter aspectRatioFitter;
    public RectTransform videoPanel;
    public bool useNativeResolution = true;
    [Min(200f)] public float videoPanelHeight = 540f;
    [Min(160f)] public float minimumVideoPanelHeight = 220f;
    [Min(300f)] public float maximumVideoPanelHeight = 1080f;

    public enum StereoDisplayMode
    {
        Auto = 0,
        ForceMono = 1,
        ForceStereo = 2
    }

    [Header("立体显示（SBS）")]
    public StereoDisplayMode stereoDisplayMode = StereoDisplayMode.Auto;
    private bool isStereoActive;
    private Material stereoUiMaterial;

    private RTCPeerConnection peerConnection;
    private VideoStreamTrack receivedVideoTrack;
    private Coroutine webRtcUpdateCoroutine;
    private Coroutine connectionCoroutine;
    private Coroutine statsCoroutine;
    private string currentServerIp = string.Empty;
    private string activeConnectionServerIp = string.Empty;
    private UnityWebRequest signalingRequest;
    private string activeConnectionStreamId = string.Empty;
    private string activeConnectionOfferPath = string.Empty;
    private string connectionState = "等待发现 PC";
    private string lastError = string.Empty;
    private int consecutiveFailures;
    private int frameWidth;
    private int frameHeight;
    private float displayedVideoFps;
    private float statusRefreshTimer;
    private float lastFrameRealtime = -100f;
    private float lastDecodedFrameRealtime = -100f;
    private uint previousDecodedFrames;
    private ulong previousBytesReceived;
    private ulong previousPacketsReceived;
    private int previousPacketsLost;
    private float previousStatsRealtime;
    private float packetLossPercent;
    private float jitterMilliseconds;
    private bool weakNetworkActive;
    private bool hasObservedTransportProgress;
    private bool connectionNeedsRestart;
    private CanvasGroup videoWindowCanvasGroup;
    // Start fully hidden. MultiCameraDisplayManager opens a stream once only
    // after middleware reports a non-zero capture FPS, or when the user opens it.
    private bool isWindowVisible;
    private bool statsWarningLogged;
    private float lastVideoStatsRealtime = -100f;
    private bool videoFpsKnown;
    private bool hasObservedDecodedProgress;
    private static Coroutine sharedWebRtcUpdateCoroutine;
    private static CameraFrameViewer sharedWebRtcUpdateOwner;
    private float defaultVideoPanelHeight;
    private bool userPanelSizeOverride;

    private const float PanelPadding = 12f;
    private const float StatusBarHeight = 44f;
    private const float StatusBarSpacing = 8f;
    private static Sprite panelRoundedCardSprite;
    private static Sprite statusPillSprite;
    private GameObject resizeHandlesRoot;
    private GameObject statusBarBgObj;

    private bool HasVideoImage => targetImage != null && targetImage.texture != null;
    private bool HasFreshVideoStats => previousStatsRealtime > 0f &&
        Time.realtimeSinceStartup - lastVideoStatsRealtime < 3f;
    private bool HasKnownVideoFps => videoFpsKnown && HasFreshVideoStats && !IsDecodedVideoStalled &&
        Time.realtimeSinceStartup - lastFrameRealtime < 3f;
    // Frozen Android counters cannot prove that rendering stopped. Only call
    // it stalled when decoding previously advanced and fresh RTP keeps arriving.
    private bool IsDecodedVideoStalled => HasFreshVideoStats && hasObservedDecodedProgress &&
        Time.realtimeSinceStartup - lastFrameRealtime < 3f &&
        Time.realtimeSinceStartup - lastDecodedFrameRealtime >= 6f;
    private string VideoFpsText => HasKnownVideoFps
        ? displayedVideoFps.ToString("F1") + " FPS" : "FPS 未知";
    private string VideoActivityText => IsDecodedVideoStalled ? "画面停滞" :
        HasKnownVideoFps && displayedVideoFps > 0f ? "LIVE" :
        receivedVideoTrack != null ? "已连接 · 统计未更新" : "连接断开 · 保留上一帧";
    public float DisplayedVideoFps => HasKnownVideoFps ? displayedVideoFps : 0f;
    public string StreamId => streamId;
    public string StreamDisplayName => streamDisplayName;
    public bool IsVideoConnected =>
        (receivedVideoTrack != null || (targetImage != null && targetImage.texture != null)) &&
        (Time.realtimeSinceStartup - lastFrameRealtime < 6f);
    public bool IsWindowVisible => isWindowVisible;
    public event Action<string, string> StreamDisabledByServer;
    public bool HasUserPanelSizeOverride => userPanelSizeOverride;
    public float CurrentOuterPanelHeight => videoPanel != null
        ? videoPanel.rect.height
        : videoPanelHeight + StatusBarHeight + StatusBarSpacing + PanelPadding * 2f;

    public string CompactStatus
    {
        get
        {
            if (!HasVideoImage)
                return streamDisplayName + ": " + connectionState +
                    (frameWidth > 0 && frameHeight > 0 ? "  " + frameWidth + "×" + frameHeight : string.Empty) +
                    "  FPS 未知";

            string modeBadge = isStereoActive ? " [3D双目]" : " [2D]";
            return streamDisplayName + modeBadge + ": WebRTC H.264  " + frameWidth + "×" + frameHeight + "\n" +
                   VideoActivityText + "  " + VideoFpsText;
        }
    }

    public bool IsStereoActive => isStereoActive;

    public void ToggleStereoMode()
    {
        if (stereoDisplayMode == StereoDisplayMode.Auto)
            stereoDisplayMode = isStereoActive ? StereoDisplayMode.ForceMono : StereoDisplayMode.ForceStereo;
        else if (stereoDisplayMode == StereoDisplayMode.ForceMono)
            stereoDisplayMode = StereoDisplayMode.ForceStereo;
        else
            stereoDisplayMode = StereoDisplayMode.ForceMono;

        UpdateStereoState();
        UpdateVideoPanelLayout();
        RefreshStatusText();
    }

    private bool DetermineStereoState()
    {
        if (stereoDisplayMode == StereoDisplayMode.ForceMono)
            return false;
        if (stereoDisplayMode == StereoDisplayMode.ForceStereo)
            return true;

        // 1. 根据流 ID 或名称特征识别
        string idLower = (streamId ?? string.Empty).ToLowerInvariant();
        string nameLower = (streamDisplayName ?? string.Empty).ToLowerInvariant();
        if (idLower.Contains("stereo") || idLower.Contains("sbs") ||
            nameLower.Contains("stereo") || nameLower.Contains("双目"))
        {
            return true;
        }

        // 2. 根据左右拼接宽屏比例自动识别 (SBS 宽高比通常为 2.2 ~ 3.6，如 1280x480=2.67, 2560x720=3.56)
        if (frameWidth > 0 && frameHeight > 0)
        {
            float rawAspect = (float)frameWidth / frameHeight;
            if (rawAspect >= 2.15f)
                return true;
        }

        return false;
    }

    private void UpdateStereoState()
    {
        isStereoActive = DetermineStereoState();
        EnsureStereoMaterial();
        if (stereoUiMaterial != null)
        {
            stereoUiMaterial.SetFloat("_StereoMode", isStereoActive ? 1.0f : 0.0f);
        }
    }

    private void EnsureStereoMaterial()
    {
        if (stereoUiMaterial == null)
        {
            Material baseMat = Resources.Load<Material>("UI-StereoSideBySide");
            if (baseMat != null)
            {
                stereoUiMaterial = new Material(baseMat)
                {
                    name = "UI_Stereo_Instance_" + streamId
                };
            }
            else
            {
                Shader shader = Shader.Find("UI/StereoSideBySide");
                if (shader != null)
                {
                    stereoUiMaterial = new Material(shader)
                    {
                        name = "UI_Stereo_Instance_" + streamId
                    };
                }
            }
        }

        if (targetImage != null && stereoUiMaterial != null && targetImage.material != stereoUiMaterial)
        {
            targetImage.material = stereoUiMaterial;
        }
    }

    private void Awake()
    {
        defaultVideoPanelHeight = videoPanelHeight;
        if (targetImage != null)
        {
            targetImage.raycastTarget = false;
            if (aspectRatioFitter == null)
                aspectRatioFitter = targetImage.GetComponent<AspectRatioFitter>();
            if (videoPanel == null)
                videoPanel = targetImage.rectTransform.parent as RectTransform;
        }

        if (aspectRatioFitter != null)
            aspectRatioFitter.enabled = false;

        if (videoStatusText == null)
        {
            if (videoPanel != null)
                videoStatusText = videoPanel.GetComponentInChildren<TMP_Text>(true);
            if (videoStatusText == null && targetImage != null)
                videoStatusText = targetImage.GetComponentInChildren<TMP_Text>(true);
        }

        if (videoStatusText != null)
        {
            videoStatusText.raycastTarget = true;
            Button btn = videoStatusText.GetComponent<Button>();
            if (btn == null)
            {
                btn = videoStatusText.gameObject.AddComponent<Button>();
                btn.transition = Selectable.Transition.ColorTint;
            }
            btn.onClick.RemoveListener(ToggleStereoMode);
            btn.onClick.AddListener(ToggleStereoMode);
        }

        SetWindowVisible(false);
        UpdateVideoPanelLayout();
    }

    public void SetDefaultVideoPanelHeight(float height)
    {
        float clamped = Mathf.Clamp(
            height,
            minimumVideoPanelHeight,
            maximumVideoPanelHeight);
        defaultVideoPanelHeight = clamped;
        if (userPanelSizeOverride)
            return;

        useNativeResolution = false;
        videoPanelHeight = clamped;
        UpdateVideoPanelLayout();
    }

    public void ResizeToOuterPanelHeight(float outerHeight)
    {
        float chromeHeight = StatusBarHeight + StatusBarSpacing + PanelPadding * 2f;
        useNativeResolution = false;
        userPanelSizeOverride = true;
        videoPanelHeight = Mathf.Clamp(
            outerHeight - chromeHeight,
            minimumVideoPanelHeight,
            maximumVideoPanelHeight);
        UpdateVideoPanelLayout();
    }

    public void ResetUserPanelSize()
    {
        userPanelSizeOverride = false;
        useNativeResolution = false;
        videoPanelHeight = Mathf.Clamp(
            defaultVideoPanelHeight > 0f ? defaultVideoPanelHeight : 540f,
            minimumVideoPanelHeight,
            maximumVideoPanelHeight);
        UpdateVideoPanelLayout();
    }

    public void SetWindowVisible(bool visible)
    {
        bool visibilityChanged = isWindowVisible != visible;
        isWindowVisible = visible;
        EnsureVideoWindowCanvasGroup();

        if (videoWindowCanvasGroup != null)
        {
            videoWindowCanvasGroup.alpha = visible ? 1f : 0f;
            videoWindowCanvasGroup.interactable = visible;
            videoWindowCanvasGroup.blocksRaycasts = visible;
        }

        // “关闭相机”同时停止该路 WebRTC，而不只是隐藏画面。
        // 多相机模式下这可以立即释放头显解码和服务端编码资源。
        if (!visible && visibilityChanged)
        {
            ClosePeerConnection(true);
            connectionNeedsRestart = false;
            connectionState = "已关闭";
        }
        else if (visible && visibilityChanged && isActiveAndEnabled)
        {
            connectionNeedsRestart = true;
            connectionState = "准备连接";
            EnsureRuntimeCoroutines();
        }
    }

    public void ResetDisabledState()
    {
        SetWindowVisible(false);
        ClosePeerConnection(true);
        activeConnectionServerIp = string.Empty;
        activeConnectionStreamId = string.Empty;
        activeConnectionOfferPath = string.Empty;
        consecutiveFailures = 0;
        lastError = string.Empty;
        connectionNeedsRestart = false;
        connectionState = "投射未开启";
        RefreshStatusText();
    }

    public void ConfigureStream(string id, string displayName, string path)
    {
        string nextId = string.IsNullOrWhiteSpace(id) ? "main" : id.Trim();
        string nextName = string.IsNullOrWhiteSpace(displayName)
            ? nextId
            : displayName.Trim();
        string nextPath = string.IsNullOrWhiteSpace(path)
            ? "/offer/" + nextId
            : path;
        bool connectionChanged = streamId != nextId || offerPath != nextPath;

        streamId = nextId;
        streamDisplayName = nextName;
        offerPath = nextPath;
        gameObject.name = "CameraStream_" + streamId;
        if (connectionChanged)
            RestartConnection();
        EnsureRuntimeCoroutines();
        UpdateVideoPanelLayout();
        RefreshStatusText();
    }

    public void RestartConnection()
    {
        string discoveredIp = poseSender != null
            ? poseSender.ReceiverIpAddress
            : currentServerIp;
        bool sameEndpoint =
            peerConnection != null &&
            !connectionNeedsRestart &&
            activeConnectionServerIp == discoveredIp &&
            activeConnectionStreamId == streamId &&
            activeConnectionOfferPath == offerPath;
        if (sameEndpoint)
        {
            // Camera discovery refreshes every few seconds. Re-applying the
            // same stream must be idempotent or all camera peers are torn down
            // on every discovery cycle.
            return;
        }

        // A cloned active panel starts OnEnable immediately and may still be
        // negotiating the template stream. Stop that inherited coroutine
        // before applying the clone's own stream id/path.
        if (connectionCoroutine != null)
        {
            StopCoroutine(connectionCoroutine);
            connectionCoroutine = null;
        }

        ClosePeerConnection(true);
        connectionNeedsRestart = isWindowVisible;
        connectionState = isWindowVisible ? "准备连接" : "已关闭";
        EnsureRuntimeCoroutines();
    }

    public void ApplyLayoutNow()
    {
        UpdateVideoPanelLayout();
    }

    private void EnsureVideoWindowCanvasGroup()
    {
        if (videoPanel == null && targetImage != null)
            videoPanel = targetImage.rectTransform.parent as RectTransform;

        if (videoPanel == null)
            return;

        if (videoWindowCanvasGroup == null)
        {
            videoWindowCanvasGroup = videoPanel.GetComponent<CanvasGroup>();
            if (videoWindowCanvasGroup == null)
                videoWindowCanvasGroup = videoPanel.gameObject.AddComponent<CanvasGroup>();
        }
    }

    private void OnEnable()
    {
        Camera.onPreRender += OnCameraPreRender;
        EnsureRuntimeCoroutines();
    }

    private void EnsureRuntimeCoroutines()
    {
        if (!isActiveAndEnabled)
            return;

        StartSharedWebRtcUpdate();
        if (connectionCoroutine == null)
            connectionCoroutine = StartCoroutine(ConnectionLoop());
        if (statsCoroutine == null)
            statsCoroutine = StartCoroutine(VideoStatsLoop());
    }

    private void OnDisable()
    {
        Camera.onPreRender -= OnCameraPreRender;
        if (connectionCoroutine != null)
            StopCoroutine(connectionCoroutine);
        if (statsCoroutine != null)
            StopCoroutine(statsCoroutine);

        connectionCoroutine = null;
        statsCoroutine = null;

        // 先关闭 PeerConnection，再停止/移交全局 WebRTC 更新循环。
        // 反过来会让 Unity WebRTC 的 NegotiationNeeded 回调访问已停止的上下文。
        ClosePeerConnection(true);
        StopSharedWebRtcUpdateIfOwner();
        webRtcUpdateCoroutine = null;
    }

    private static void OnCameraPreRender(Camera cam)
    {
        if (cam == null) return;
        float eye = (cam.stereoActiveEye == Camera.MonoOrStereoscopicEye.Right) ? 1.0f : 0.0f;
        Shader.SetGlobalFloat("_GlobalStereoEyeIndex", eye);
    }

    private void StartSharedWebRtcUpdate()
    {
        if (sharedWebRtcUpdateCoroutine != null)
            return;
        sharedWebRtcUpdateOwner = this;
        sharedWebRtcUpdateCoroutine = StartCoroutine(WebRTC.Update());
        webRtcUpdateCoroutine = sharedWebRtcUpdateCoroutine;
    }

    private void StopSharedWebRtcUpdateIfOwner()
    {
        if (sharedWebRtcUpdateOwner != this || sharedWebRtcUpdateCoroutine == null)
            return;

        StopCoroutine(sharedWebRtcUpdateCoroutine);
        sharedWebRtcUpdateCoroutine = null;
        sharedWebRtcUpdateOwner = null;

        CameraFrameViewer replacement = FindObjectsOfType<CameraFrameViewer>(true)
            .FirstOrDefault(viewer => viewer != this && viewer.isActiveAndEnabled);
        if (replacement != null)
            replacement.StartSharedWebRtcUpdate();
    }

    private void Update()
    {
        if (poseSender != null && (!poseSender.HasCameraControl ||
            (!string.IsNullOrEmpty(activeConnectionServerIp) && activeConnectionServerIp != poseSender.ReceiverIpAddress)))
        {
            if (connectionCoroutine != null && (!string.IsNullOrEmpty(activeConnectionServerIp) || peerConnection != null))
            {
                StopCoroutine(connectionCoroutine);
                connectionCoroutine = null;
            }
            if (peerConnection != null || receivedVideoTrack != null ||
                (targetImage != null && targetImage.texture != null))
                ClosePeerConnection(true);
            currentServerIp = string.Empty;
            activeConnectionServerIp = string.Empty;
            connectionNeedsRestart = false;
            connectionState = "等待本机取得控制权";
            EnsureRuntimeCoroutines();
        }
        statusRefreshTimer += Time.unscaledDeltaTime;
        if (statusRefreshTimer >= 0.25f)
        {
            statusRefreshTimer = 0f;
            EvaluateWeakNetworkHealth();
            RefreshStatusText();
        }
    }

    private void EvaluateWeakNetworkHealth()
    {
        if (!isWindowVisible || peerConnection == null || receivedVideoTrack == null)
        {
            weakNetworkActive = false;
            return;
        }

        float now = Time.realtimeSinceStartup;
        float transportAge = now - lastFrameRealtime;
        bool statsDegraded = packetLossPercent >= packetLossWarningPercent ||
                             jitterMilliseconds >= 100f;
        // Unity WebRTC 3.0 on PICO does not always advance framesDecoded, and
        // OnVideoReceived normally fires only for the first frame / size
        // changes.  Treat RTP packet activity as the authoritative liveness
        // signal so a healthy stream is never disconnected every few seconds.
        weakNetworkActive = (hasObservedTransportProgress &&
                             transportAge >= weakNetworkWarningSeconds) ||
                            statsDegraded;

        // Do not tear down a Connected peer from stats alone. Unity WebRTC
        // 3.0-pre.8 on PICO can freeze bytesReceived / packetsReceived while
        // video continues to render. Reconnects are driven only by real
        // Failed callbacks; weak periods retain the last frame and allow ICE
        // and WebRTC congestion control to recover in place.
        if (weakNetworkActive && transportAge >= weakNetworkWarningSeconds)
        {
            connectionState = "弱网缓冲，保留上一帧";
        }
    }

    private IEnumerator ConnectionLoop()
    {
        while (true)
        {
            if (!isWindowVisible)
            {
                yield return new WaitForSecondsRealtime(0.25f);
                continue;
            }

            if (poseSender == null)
            {
                poseSender = FindObjectOfType<UdpPoseSender>(true);
                connectionState = poseSender == null
                    ? "未设置 UdpPoseSender"
                    : "等待发现 PC";
                yield return new WaitForSecondsRealtime(1f);
                continue;
            }

            string discoveredIp = poseSender.ReceiverIpAddress;
            if (!poseSender.HasCameraControl)
            {
                connectionState = "等待本机取得控制权";
                yield return new WaitForSecondsRealtime(0.25f);
                continue;
            }
            if (!string.IsNullOrEmpty(discoveredIp))
            {
                if (string.IsNullOrEmpty(currentServerIp))
                {
                    currentServerIp = discoveredIp;
                }
                else if (currentServerIp != discoveredIp && peerConnection == null)
                {
                    currentServerIp = discoveredIp;
                }
            }

            if (string.IsNullOrEmpty(currentServerIp))
            {
                connectionState = "等待发现 PC";
                yield return new WaitForSecondsRealtime(0.5f);
                continue;
            }

            // 如果当前连接正常（或正在稳定接收画面），绝对不要主动断开！
            if (peerConnection != null)
            {
                if (!connectionNeedsRestart)
                {
                    yield return new WaitForSecondsRealtime(1.0f);
                    continue;
                }

                // 仅在明确出错需要重试时清理旧连接
                ClosePeerConnection(false);
                connectionNeedsRestart = false;
            }

            connectionNeedsRestart = false;
            Debug.Log($"[Camera WebRTC] {streamId} -> http://{currentServerIp}:{videoPort}{offerPath}");
            // Yield the enumerator directly so cancellation also stops negotiation.
            yield return ConnectToServer(currentServerIp);

            if (peerConnection == null || connectionNeedsRestart)
            {
                float retryDelay = Mathf.Min(
                    maximumReconnectDelaySeconds,
                    reconnectDelaySeconds * Mathf.Pow(
                        1.6f,
                        Mathf.Clamp(consecutiveFailures, 0, 6)));
                yield return new WaitForSecondsRealtime(retryDelay);
            }
            else
            {
                yield return new WaitForSecondsRealtime(1.0f);
            }
        }
    }

    private IEnumerator ConnectToServer(string serverIp)
    {
        if (poseSender == null || !poseSender.HasCameraControl || poseSender.ReceiverIpAddress != serverIp)
            yield break;
        connectionState = "正在协商 WebRTC";
        lastError = string.Empty;
        activeConnectionServerIp = serverIp;
        activeConnectionStreamId = streamId;
        activeConnectionOfferPath = offerPath;

        RTCConfiguration configuration = default;
        RTCPeerConnection activePeer = new RTCPeerConnection(ref configuration);
        peerConnection = activePeer;
        activePeer.OnIceConnectionChange = OnIceConnectionChange;
        activePeer.OnConnectionStateChange = OnConnectionStateChange;
        activePeer.OnTrack = OnTrack;

        var init = new RTCRtpTransceiverInit
        {
            direction = RTCRtpTransceiverDirection.RecvOnly
        };
        RTCRtpTransceiver transceiver =
            activePeer.AddTransceiver(TrackKind.Video, init);

        // Keep native receiver repair codecs; advertising RED/ULPFEC does not itself enable FEC.
        // The server may select VP8 for experimental ULPFEC; H.264 stays the normal preference.
        RTCRtpCodecCapability[] preferredCodecs =
            RTCRtpReceiver.GetCapabilities(TrackKind.Video).codecs
                .Where(codec =>
                    string.Equals(codec.mimeType, "video/H264", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(codec.mimeType, "video/VP8", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(codec.mimeType, "video/rtx", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(codec.mimeType, "video/red", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(codec.mimeType, "video/ulpfec", StringComparison.OrdinalIgnoreCase))
                .OrderBy(codec => string.Equals(codec.mimeType, "video/H264", StringComparison.OrdinalIgnoreCase) ? 0 :
                    string.Equals(codec.mimeType, "video/VP8", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .ToArray();

        if (preferredCodecs.Length > 0)
        {
            RTCErrorType codecError = transceiver.SetCodecPreferences(preferredCodecs);
            if (codecError != RTCErrorType.None)
            {
                Debug.LogWarning("设置视频首选编解码器提示: " + codecError);
            }
        }

        RTCSessionDescriptionAsyncOperation offerOperation = activePeer.CreateOffer();
        yield return offerOperation;
        if (!isWindowVisible || peerConnection != activePeer)
            yield break;
        if (offerOperation.IsError)
        {
            FailConnection("创建 Offer 失败: " + offerOperation.Error.message);
            yield break;
        }

        RTCSessionDescription offer = offerOperation.Desc;
        RTCSetSessionDescriptionAsyncOperation localOperation =
            activePeer.SetLocalDescription(ref offer);
        yield return localOperation;
        if (!isWindowVisible || peerConnection != activePeer)
            yield break;
        if (localOperation.IsError)
        {
            FailConnection("设置本地 SDP 失败: " + localOperation.Error.message);
            yield break;
        }

        // 局域网直连等待 ICE 候选收集（最多 3.5 秒）
        // 需要给足时间让所有 host candidate 收集完毕，否则 Offer SDP 不完整导致对端 ICE 永远 checking
        float iceDeadline = Time.realtimeSinceStartup + 3.5f;
        while (isWindowVisible &&
               peerConnection == activePeer &&
               activePeer.GatheringState != RTCIceGatheringState.Complete &&
               Time.realtimeSinceStartup < iceDeadline)
        {
            yield return null;
        }

        if (!isWindowVisible || peerConnection != activePeer)
            yield break;

        RTCSessionDescription localDescription = activePeer.LocalDescription;
        var offerJson = new SessionDescriptionJson
        {
            sdp = localDescription.sdp,
            type = "offer"
        };

        byte[] body = Encoding.UTF8.GetBytes(JsonUtility.ToJson(offerJson));
        int targetPort = (videoPort > 0) ? videoPort : 7876;
        string normPath = string.IsNullOrEmpty(offerPath) ? "/offer" : (offerPath.StartsWith("/") ? offerPath : "/" + offerPath);
        string url = "http://" + serverIp + ":" + targetPort + normPath;

        string lastHttpError = string.Empty;
        SessionDescriptionJson answerJson = null;

        using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
        {
            if (poseSender == null || !poseSender.HasCameraControl || poseSender.ReceiverIpAddress != serverIp)
            {
                if (peerConnection == activePeer)
                    ClosePeerConnection(false);
                yield break;
            }
            request.uploadHandler = new UploadHandlerRaw(body);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            // 给服务端 ICE gathering（最多 2s）+ 网络往返留足余量
            // 必须 > 服务端 ICE gather 上限（2s）+ Answer 序列化/传输时间
            request.timeout = 12;
            signalingRequest = request;
            yield return request.SendWebRequest();
            if (signalingRequest == request)
                signalingRequest = null;
            if (!isWindowVisible || peerConnection != activePeer)
                yield break;
            if (poseSender == null || !poseSender.HasCameraControl || poseSender.ReceiverIpAddress != serverIp)
            {
                if (peerConnection == activePeer)
                    ClosePeerConnection(false);
                yield break;
            }

            if (request.result != UnityWebRequest.Result.Success)
            {
                string reasonHeader = (request.GetResponseHeader("X-Camera-Reason") ?? string.Empty).Trim();
                string bodyText = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;
                if (string.Equals(reasonHeader, "disabled", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(reasonHeader, "stream_disabled", StringComparison.OrdinalIgnoreCase))
                {
                    ResetDisabledState();
                    StreamDisabledByServer?.Invoke(streamId, reasonHeader);
                    yield break;
                }
                lastHttpError = !string.IsNullOrEmpty(bodyText)
                    ? request.error + " (" + bodyText.Trim() + ")"
                    : request.error + " (URL: " + url + ")";
                FailConnection("信令请求失败: " + lastHttpError);
                yield break;
            }

            try
            {
                answerJson = JsonUtility.FromJson<SessionDescriptionJson>(request.downloadHandler.text);
            }
            catch (Exception exception)
            {
                FailConnection("JSON解析错误: " + exception.Message);
                yield break;
            }
        }

        if (!isWindowVisible || peerConnection != activePeer)
            yield break;

        if (answerJson == null || string.IsNullOrEmpty(answerJson.sdp))
        {
            FailConnection("机器人未返回有效 SDP Answer");
            yield break;
        }

        var answer = new RTCSessionDescription
        {
            type = RTCSdpType.Answer,
            sdp = answerJson.sdp
        };

        RTCSetSessionDescriptionAsyncOperation remoteOperation =
            activePeer.SetRemoteDescription(ref answer);
        yield return remoteOperation;
        if (!isWindowVisible || peerConnection != activePeer)
            yield break;
        if (remoteOperation.IsError)
        {
            FailConnection("设置远端 SDP 失败: " + remoteOperation.Error.message);
            yield break;
        }

        BeginReceiverTelemetry(activePeer, serverIp, activeConnectionStreamId, answerJson.telemetry_session_id);
        connectionState = "等待视频帧";
    }

    private void OnTrack(RTCTrackEvent trackEvent)
    {
        if (!(trackEvent.Track is VideoStreamTrack videoTrack))
            return;

        receivedVideoTrack = videoTrack;
        receivedVideoTrack.OnVideoReceived += OnVideoReceived;
        lastFrameRealtime = Time.realtimeSinceStartup;
        lastDecodedFrameRealtime = lastFrameRealtime;
        weakNetworkActive = false;
        connectionState = "已连接 H.264";
    }

    private void OnVideoReceived(Texture texture)
    {
        if (texture == null)
            return;

        // Unity WebRTC 只在首帧/尺寸变化时触发 OnVideoReceived，不能用它统计视频 FPS。
        // 实时帧率和后续活跃时间由 VideoStatsLoop 的 RTP 统计更新。
        lastFrameRealtime = Time.realtimeSinceStartup;
        lastDecodedFrameRealtime = lastFrameRealtime;
        consecutiveFailures = 0;
        weakNetworkActive = false;

        if (targetImage != null && targetImage.texture != texture)
            targetImage.texture = texture;

        frameWidth = texture.width;
        frameHeight = texture.height;
        if (aspectRatioFitter != null && frameHeight > 0)
            aspectRatioFitter.aspectRatio = (float)frameWidth / frameHeight;
        UpdateVideoPanelLayout();

        connectionState = "已连接 H.264";
    }

    private IEnumerator VideoStatsLoop()
    {
        var wait = new WaitForSecondsRealtime(1f);

        while (true)
        {
            yield return wait;

            RTCPeerConnection statsConnection = peerConnection;
            if (statsConnection == null || receivedVideoTrack == null)
            {
                displayedVideoFps = 0f;
                videoFpsKnown = false;
                continue;
            }

            RTCStatsReportAsyncOperation operation;
            try
            {
                // 使用完整 PeerConnection 的单次统计，避免 Android 上 Receiver GetStats 重入。
                operation = statsConnection.GetStats();
            }
            catch (Exception exception)
            {
                WarnStatsOnce(exception.Message);
                continue;
            }

            yield return operation;

            // 统计等待期间如果连接已被替换，丢弃旧连接结果。
            if (statsConnection != peerConnection)
            {
                if (!operation.IsError && operation.Value != null)
                    operation.Value.Dispose();
                continue;
            }

            if (operation.IsError || operation.Value == null)
            {
                WarnStatsOnce(operation.IsError ? operation.Error.message : "empty report");
                continue;
            }

            RTCStatsReport report = operation.Value;
            try
            {
                RTCInboundRTPStreamStats[] inboundStreams = report.Stats.Values
                    .OfType<RTCInboundRTPStreamStats>()
                    .ToArray();
                RTCInboundRTPStreamStats inbound = inboundStreams
                    .FirstOrDefault(item => string.Equals(item.kind, "video", StringComparison.OrdinalIgnoreCase))
                    ?? inboundStreams.FirstOrDefault();

                if (inbound == null)
                {
                    WarnStatsOnce("video inbound-rtp not ready");
                    continue;
                }

                // Capture defined native stats before legacy UI property fallbacks.
                QueueReceiverTelemetry(inbound, statsConnection);
                statsWarningLogged = false;
                float now = Time.realtimeSinceStartup;
                ulong currentBytes = inbound.bytesReceived;
                ulong currentPackets = inbound.packetsReceived;
                uint currentFrames = inbound.framesDecoded > 0 ? inbound.framesDecoded : inbound.framesReceived;
                bool frameAdvanced = currentFrames > previousDecodedFrames;
                bool transportAdvanced = currentBytes > previousBytesReceived || currentPackets > previousPacketsReceived;
                lastVideoStatsRealtime = now;
                // A cached FPS value with frozen counters is not a current measurement.
                videoFpsKnown = previousStatsRealtime > 0f &&
                    (frameAdvanced || (transportAdvanced && inbound.framesPerSecond > 0));

                if (previousStatsRealtime > 0f && transportAdvanced)
                    hasObservedTransportProgress = true;

                if (frameAdvanced || transportAdvanced)
                {
                    lastFrameRealtime = now;
                    consecutiveFailures = 0;
                }
                if (frameAdvanced)
                {
                    lastDecodedFrameRealtime = now;
                    hasObservedDecodedProgress = true;
                }

                if (previousStatsRealtime > 0f)
                {
                    ulong receivedDelta = currentPackets >= previousPacketsReceived
                        ? currentPackets - previousPacketsReceived
                        : 0;
                    int currentLost = Mathf.Max(0, inbound.packetsLost);
                    int lostDelta = Mathf.Max(0, currentLost - previousPacketsLost);
                    double totalDelta = receivedDelta + (double)lostDelta;
                    packetLossPercent = totalDelta > 0.0
                        ? (float)(lostDelta * 100.0 / totalDelta)
                        : 0f;
                    previousPacketsLost = currentLost;
                }
                jitterMilliseconds = Mathf.Max(0f, (float)inbound.jitter * 1000f);

                if (previousStatsRealtime > 0f && currentFrames >= previousDecodedFrames)
                {
                    float elapsed = now - previousStatsRealtime;
                    uint decodedDelta = currentFrames - previousDecodedFrames;
                    if (elapsed > 0f && decodedDelta > 0)
                        displayedVideoFps = decodedDelta / elapsed;
                    else
                        displayedVideoFps = inbound.framesPerSecond > 0
                            ? (float)inbound.framesPerSecond
                            : 0f;
                }
                else
                {
                    displayedVideoFps = inbound.framesPerSecond > 0
                        ? (float)inbound.framesPerSecond
                        : 0f;
                }

                previousDecodedFrames = currentFrames;
                previousBytesReceived = currentBytes;
                previousPacketsReceived = currentPackets;
                previousStatsRealtime = now;

                if (inbound.frameWidth > 0 && inbound.frameHeight > 0 &&
                    (frameWidth != (int)inbound.frameWidth || frameHeight != (int)inbound.frameHeight))
                {
                    frameWidth = (int)inbound.frameWidth;
                    frameHeight = (int)inbound.frameHeight;
                    UpdateVideoPanelLayout();
                }
            }
            catch (Exception exception)
            {
                WarnStatsOnce(exception.Message);
            }
            finally
            {
                report.Dispose();
            }
        }
    }

    private void WarnStatsOnce(string message)
    {
        if (statsWarningLogged)
            return;

        statsWarningLogged = true;
        videoFpsKnown = false;
        Debug.LogWarning("WebRTC 视频统计暂不可用: " + message);
    }

    private void UpdateVideoPanelLayout()
    {
        UpdateStereoState();

        float effectiveFrameWidth = isStereoActive ? (frameWidth * 0.5f) : frameWidth;
        float effectiveFrameHeight = frameHeight;

        float videoHeight = videoPanelHeight;
        float videoWidth = videoPanelHeight * (16f / 9f);

        if (effectiveFrameWidth > 0 && effectiveFrameHeight > 0)
        {
            float aspect = Mathf.Clamp(effectiveFrameWidth / effectiveFrameHeight, 0.5f, 3f);
            videoHeight = useNativeResolution ? effectiveFrameHeight : videoPanelHeight;
            videoWidth = useNativeResolution ? effectiveFrameWidth : videoHeight * aspect;
        }

        if (aspectRatioFitter != null)
        {
            aspectRatioFitter.enabled = false;
        }

        float totalPanelWidth = Mathf.Max(videoWidth + PanelPadding * 2f, 480f);
        float totalPanelHeight = videoHeight + StatusBarHeight + StatusBarSpacing + PanelPadding * 2f;

        // 1. 设置外层主面板尺寸与卡片样式 (现代磨砂悬浮卡片)
        if (videoPanel != null)
        {
            videoPanel.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, totalPanelWidth);
            videoPanel.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, totalPanelHeight);

            Image panelImg = videoPanel.GetComponent<Image>();
            if (panelImg != null)
            {
                panelImg.sprite = GetRoundedCardSprite(24f);
                panelImg.type = Image.Type.Sliced;
                panelImg.color = new Color(0.045f, 0.06f, 0.09f, 0.94f);
            }
        }

        // 2. 视频画面放置在面板上半部分（紧贴顶部 padding，与底部状态栏完全分离）
        if (targetImage != null)
        {
            if (videoPanel != null && targetImage.transform.parent != videoPanel.transform)
            {
                targetImage.transform.SetParent(videoPanel.transform, false);
            }

            RectTransform imgRect = targetImage.rectTransform;
            imgRect.anchorMin = new Vector2(0.5f, 0.5f);
            imgRect.anchorMax = new Vector2(0.5f, 0.5f);
            imgRect.pivot = new Vector2(0.5f, 0.5f);
            imgRect.localScale = Vector3.one;
            imgRect.localRotation = Quaternion.identity;
            imgRect.sizeDelta = new Vector2(videoWidth, videoHeight);

            float videoCenterY = (totalPanelHeight * 0.5f) - PanelPadding - (videoHeight * 0.5f);
            imgRect.anchoredPosition = new Vector2(0f, videoCenterY);
            targetImage.raycastTarget = false;
        }

        // 3. 底部空白处状态栏背景 (Sleek Dark Pill)
        if (videoPanel != null)
        {
            if (statusBarBgObj == null)
            {
                Transform found = videoPanel.Find("StatusBarBackground");
                if (found != null)
                    statusBarBgObj = found.gameObject;
                else
                {
                    statusBarBgObj = new GameObject("StatusBarBackground", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                    statusBarBgObj.transform.SetParent(videoPanel.transform, false);
                }
            }

            if (statusBarBgObj != null)
            {
                RectTransform bgRect = statusBarBgObj.GetComponent<RectTransform>();
                bgRect.anchorMin = new Vector2(0.5f, 0.5f);
                bgRect.anchorMax = new Vector2(0.5f, 0.5f);
                bgRect.pivot = new Vector2(0.5f, 0.5f);
                bgRect.localScale = Vector3.one;
                bgRect.localRotation = Quaternion.identity;
                bgRect.sizeDelta = new Vector2(videoWidth, StatusBarHeight);

                float statusCenterY = (-totalPanelHeight * 0.5f) + PanelPadding + (StatusBarHeight * 0.5f);
                bgRect.anchoredPosition = new Vector2(0f, statusCenterY);

                Image bgImg = statusBarBgObj.GetComponent<Image>();
                if (bgImg != null)
                {
                    bgImg.sprite = GetStatusPillSprite(14f);
                    bgImg.type = Image.Type.Sliced;
                    bgImg.color = new Color(0.08f, 0.105f, 0.145f, 0.92f);
                    bgImg.raycastTarget = false;
                }
            }
        }

        // 4. 状态文字放置在底部空白处状态栏中（完全移出视频画面）
        if (videoStatusText != null)
        {
            if (videoPanel != null && videoStatusText.transform.parent != videoPanel.transform)
            {
                videoStatusText.transform.SetParent(videoPanel.transform, false);
            }

            if (videoStatusText.font == null && TMP_Settings.defaultFontAsset != null)
                videoStatusText.font = TMP_Settings.defaultFontAsset;

            videoStatusText.gameObject.SetActive(true);
            videoStatusText.raycastTarget = false;
            videoStatusText.enableAutoSizing = true;
            videoStatusText.fontSizeMin = 14f;
            videoStatusText.fontSizeMax = 20f;
            videoStatusText.fontSize = 20f;
            videoStatusText.horizontalAlignment = HorizontalAlignmentOptions.Center;
            videoStatusText.verticalAlignment = VerticalAlignmentOptions.Middle;
            videoStatusText.enableWordWrapping = false;
            videoStatusText.overflowMode = TextOverflowModes.Ellipsis;
            videoStatusText.margin = new Vector4(12f, 0f, 12f, 0f);
            videoStatusText.transform.SetAsLastSibling();

            RectTransform statusRect = videoStatusText.rectTransform;
            statusRect.anchorMin = new Vector2(0.5f, 0.5f);
            statusRect.anchorMax = new Vector2(0.5f, 0.5f);
            statusRect.pivot = new Vector2(0.5f, 0.5f);
            statusRect.localScale = Vector3.one;
            statusRect.localRotation = Quaternion.identity;
            statusRect.sizeDelta = new Vector2(videoWidth, StatusBarHeight);

            float statusCenterY = (-totalPanelHeight * 0.5f) + PanelPadding + (StatusBarHeight * 0.5f);
            statusRect.anchoredPosition = new Vector2(0f, statusCenterY);
        }

        EnsureResizeHandles();
    }

    private void EnsureResizeHandles()
    {
        if (videoPanel == null)
            return;

        if (resizeHandlesRoot == null)
        {
            Transform found = videoPanel.Find("ResizeHandles");
            if (found != null)
            {
                resizeHandlesRoot = found.gameObject;
            }
            else
            {
                resizeHandlesRoot = new GameObject(
                    "ResizeHandles",
                    typeof(RectTransform));
                resizeHandlesRoot.transform.SetParent(videoPanel, false);

                CreateResizeHandle("BottomLeft", new Vector2(0f, 0f), new Vector2(10f, 10f));
                CreateResizeHandle("BottomRight", new Vector2(1f, 0f), new Vector2(-10f, 10f));
                CreateResizeHandle("TopLeft", new Vector2(0f, 1f), new Vector2(10f, -10f));
                CreateResizeHandle("TopRight", new Vector2(1f, 1f), new Vector2(-10f, -10f));
            }
        }

        RectTransform rootRect = resizeHandlesRoot.GetComponent<RectTransform>();
        rootRect.anchorMin = Vector2.zero;
        rootRect.anchorMax = Vector2.one;
        rootRect.offsetMin = Vector2.zero;
        rootRect.offsetMax = Vector2.zero;
        rootRect.localScale = Vector3.one;
        rootRect.localRotation = Quaternion.identity;
        resizeHandlesRoot.transform.SetAsLastSibling();
    }

    private void CreateResizeHandle(
        string handleName,
        Vector2 anchor,
        Vector2 anchoredPosition)
    {
        GameObject handle = new GameObject(
            handleName,
            typeof(RectTransform),
            typeof(CanvasRenderer),
            typeof(Image));
        handle.transform.SetParent(resizeHandlesRoot.transform, false);
        RectTransform rect = handle.GetComponent<RectTransform>();
        rect.anchorMin = anchor;
        rect.anchorMax = anchor;
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(18f, 18f);
        rect.anchoredPosition = anchoredPosition;

        Image image = handle.GetComponent<Image>();
        image.sprite = GetStatusPillSprite(9f);
        image.type = Image.Type.Sliced;
        image.color = new Color(0f, 0.78f, 1f, 0.75f);
        image.raycastTarget = false;
    }

    private void OnIceConnectionChange(RTCIceConnectionState state)
    {
        Debug.Log("[Camera WebRTC] " + streamId + " ICE -> " + state);
        if (state == RTCIceConnectionState.Connected || state == RTCIceConnectionState.Completed)
        {
            connectionState = "已连接 H.264";
            lastError = string.Empty;
        }
        else
        {
            connectionState = "ICE: " + state;
        }

        if (state == RTCIceConnectionState.Failed)
        {
            consecutiveFailures++;
            connectionNeedsRestart = true;
        }
    }

    private void OnConnectionStateChange(RTCPeerConnectionState state)
    {
        Debug.Log("[Camera WebRTC] " + streamId + " peer -> " + state);
        if (state == RTCPeerConnectionState.Connected)
        {
            connectionState = "已连接 H.264";
            lastError = string.Empty;
        }
        else if (state == RTCPeerConnectionState.Disconnected)
        {
            // Disconnected is commonly transient on Wi-Fi.  Keep the peer
            // alive and let ICE recover; the RTP liveness watchdog will
            // restart only if media traffic actually stops for several
            // seconds.
            connectionState = "网络波动，等待恢复";
            weakNetworkActive = true;
        }
        else if (state == RTCPeerConnectionState.Failed)
        {
            consecutiveFailures++;
            connectionNeedsRestart = true;
        }
        else if (state == RTCPeerConnectionState.Closed)
        {
            // ClosePeerConnection() is used during normal stream refreshes
            // and shutdown. Unity WebRTC can dispatch this callback after
            // the delegates have already been cleared. Treating that queued
            // Closed event as a fault causes an endless reconnect loop.
            connectionState = "连接已关闭";
        }
    }

    private void FailConnection(string message)
    {
        consecutiveFailures++;
        lastError = message;
        connectionState = "连接失败，准备重试";
        connectionNeedsRestart = true;
        Debug.LogWarning("相机 WebRTC: " + message);
    }

    private void ClosePeerConnection(bool clearTexture = false)
    {
        ResetReceiverTelemetry();
        if (signalingRequest != null)
        {
            try { signalingRequest.Abort(); }
            catch (ObjectDisposedException) { }
            signalingRequest = null;
        }
        if (receivedVideoTrack != null)
            receivedVideoTrack.OnVideoReceived -= OnVideoReceived;
        receivedVideoTrack = null;
        previousDecodedFrames = 0;
        previousBytesReceived = 0;
        previousPacketsReceived = 0;
        previousPacketsLost = 0;
        previousStatsRealtime = 0f;
        displayedVideoFps = 0f;
        packetLossPercent = 0f;
        jitterMilliseconds = 0f;
        weakNetworkActive = false;
        hasObservedTransportProgress = false;
        statsWarningLogged = false;
        videoFpsKnown = false;
        hasObservedDecodedProgress = false;
        lastVideoStatsRealtime = -100f;

        if (peerConnection != null)
        {
            peerConnection.OnTrack = null;
            peerConnection.OnIceConnectionChange = null;
            peerConnection.OnConnectionStateChange = null;
            peerConnection.Close();
            peerConnection.Dispose();
            peerConnection = null;
        }

        if (clearTexture && targetImage != null)
            targetImage.texture = null;
    }

    private void RefreshStatusText()
    {
        if (videoStatusText == null)
            return;

        if (HasVideoImage)
        {
            bool live = HasKnownVideoFps && displayedVideoFps > 0f && !IsDecodedVideoStalled;
            string activity = VideoActivityText;
            if (live && weakNetworkActive)
                activity = "LIVE · 弱网";
            string color = live && !weakNetworkActive ? "#00E676" : "#FFB826";
            string liveState = "<color=" + color + ">● " + activity + "</color>";
            string modeBadge = isStereoActive
                ? "  <color=#00E5FF><b>[3D双目]</b></color>"
                : "  <color=#8E8E93>[2D单目]</color>";
            string quality = packetLossPercent >= 0.1f
                ? "  <color=#FFB826>丢包 " + packetLossPercent.ToString("F1") + "%</color>"
                : string.Empty;
            videoStatusText.text =
                "<b>" + streamDisplayName + "</b>" + modeBadge + "  " + liveState + "  " + frameWidth + "×" + frameHeight +
                "  <color=#00C7FF>" + VideoFpsText + "</color>" + quality +
                "  (PC: " + currentServerIp + ")";
            return;
        }

        string knownResolution = frameWidth > 0 && frameHeight > 0
            ? "  " + frameWidth + "×" + frameHeight : string.Empty;
        videoStatusText.text = "<b>" + streamDisplayName + "</b>  <color=#FFB826>● " + connectionState + "</color>" +
            knownResolution + "  <color=#00C7FF>FPS 未知</color>";
        if (!string.IsNullOrEmpty(lastError))
            videoStatusText.text += "  <size=80%><color=#FF4D4D>(" + lastError + ")</color></size>";
    }

    #region 高清程序化圆角纹理生成器
    private static Sprite GetRoundedCardSprite(float radius = 20f)
    {
        if (panelRoundedCardSprite == null)
            panelRoundedCardSprite = GenerateSdfRoundedRectSprite("CameraPanelCard", radius);
        return panelRoundedCardSprite;
    }

    private static Sprite GetStatusPillSprite(float radius = 12f)
    {
        if (statusPillSprite == null)
            statusPillSprite = GenerateSdfRoundedRectSprite("CameraStatusPill", radius);
        return statusPillSprite;
    }

    private static Sprite GenerateSdfRoundedRectSprite(string name, float cornerRadius)
    {
        const int size = 128;
        Texture2D texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
        texture.name = name;
        texture.wrapMode = TextureWrapMode.Clamp;
        texture.filterMode = FilterMode.Bilinear;

        Vector2 halfSize = new Vector2(size * 0.5f, size * 0.5f);
        float r = Mathf.Clamp(cornerRadius, 4f, 60f);
        Vector2 innerBox = halfSize - new Vector2(r, r);
        float aa = 2f;

        Color[] colors = new Color[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                Vector2 p = new Vector2(x - halfSize.x + 0.5f, y - halfSize.y + 0.5f);
                Vector2 d = new Vector2(Mathf.Abs(p.x), Mathf.Abs(p.y)) - innerBox;
                float dist = Mathf.Max(0f, Mathf.Max(d.x, d.y)) +
                             Mathf.Min(0f, Mathf.Max(d.x, d.y));
                if (d.x > 0f && d.y > 0f)
                    dist = d.magnitude;

                float alpha = Mathf.Clamp01((r - dist) / aa);
                colors[y * size + x] = new Color(1f, 1f, 1f, alpha);
            }
        }
        texture.SetPixels(colors);
        texture.Apply();

        int border = Mathf.RoundToInt(r + 2f);
        return Sprite.Create(texture, new Rect(0, 0, size, size),
            new Vector2(0.5f, 0.5f), 100f, 0,
            SpriteMeshType.FullRect, new Vector4(border, border, border, border));
    }
    #endregion
}
