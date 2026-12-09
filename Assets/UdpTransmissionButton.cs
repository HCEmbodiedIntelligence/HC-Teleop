using System;
using System.Collections.Generic;
using HcTeleop.HandTracking;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

[RequireComponent(typeof(Button))]
public class UdpTransmissionButton : MonoBehaviour
{
    [Header("引用")]
    public UdpPoseSender poseSender;
    public TMP_Text buttonText;
    public TMP_Text statusText;

    [Header("状态刷新")]
    [Range(0.1f, 2f)] public float statusRefreshInterval = 0.2f;

    private Button udpButton;
    private CameraFrameViewer videoViewer;
    private MultiCameraDisplayManager multiCameraManager;
    private ControllerVisualState visualState;

    // UI 控件引用
    private Image udpRing;
    private TMP_Text udpCaption;
    private TMP_Text udpIcon;
    private RectTransform emergencyBanner;
    private TMP_Text emergencyText;

    private Image cameraRing;
    private TMP_Text cameraCaption;
    private TMP_Text cameraIcon;
    private Button cameraButton;

    private Image recRing;
    private TMP_Text recCaption;
    private TMP_Text recIcon;
    private Button recButton;

    private RectTransform cameraStreamRow;
    private string cameraStreamSignature = string.Empty;
    private readonly Dictionary<string, Image> cameraStreamRings =
        new Dictionary<string, Image>();
    private readonly Dictionary<string, TMP_Text> cameraStreamValues =
        new Dictionary<string, TMP_Text>();
    private readonly Dictionary<string, TMP_Text> cameraStreamCaptions =
        new Dictionary<string, TMP_Text>();

    private Image modeSwitchRing;
    private TMP_Text modeSwitchIcon;
    private TMP_Text modeSwitchCaption;

    private Image markerRing;
    private TMP_Text markerCaption;

    private Image headStatusDot;
    private Image leftStatusDot;
    private Image rightStatusDot;
    private TMP_Text trackingTitleText;
    private TMP_Text leftPillLabel;
    private TMP_Text rightPillLabel;
    private TMP_Text trackingSummaryText;
    private TMP_Text headsetStatusText;
    private float headsetStatusRefreshTimer;
    private DeviceSourceSelector cachedSourceSelector;

    private float refreshTimer;

    // 现代配色方案 (Sci-Fi Glassmorphism)
    private readonly Color colorActiveGreen = new Color(0.06f, 0.94f, 0.54f, 1f);     // #0FF08A
    private readonly Color colorActiveCyan = new Color(0.0f, 0.78f, 1.0f, 1f);        // #00C7FF
    private readonly Color colorActiveRed = new Color(1.0f, 0.22f, 0.32f, 1f);        // #FF3852
    private readonly Color colorWarningAmber = new Color(1.0f, 0.74f, 0.16f, 1f);     // #FFBC29
    private readonly Color colorOffRed = new Color(0.85f, 0.2f, 0.25f, 0.85f);
    private readonly Color colorNeutralRing = new Color(0.35f, 0.42f, 0.52f, 0.65f);
    private readonly Color colorTextMuted = new Color(0.62f, 0.70f, 0.80f, 1f);

    private readonly Color colorPanelBg = new Color(0.045f, 0.06f, 0.09f, 0.94f);
    private readonly Color colorRowBg = new Color(0.08f, 0.105f, 0.145f, 0.92f);
    private readonly Color colorButtonBg = new Color(0.14f, 0.18f, 0.24f, 0.96f);
    private readonly Color colorCardBg = new Color(0.11f, 0.14f, 0.19f, 0.85f);

    private void Awake()
    {
        udpButton = GetComponent<Button>();
        videoViewer = FindObjectOfType<CameraFrameViewer>(true);
        EnsureMultiCameraManager();
        visualState = EnsureControllerVisualState();
        BuildInterface();
    }

    private void BuildInterface()
    {
        RectTransform panel = transform.parent as RectTransform;
        if (panel == null)
            return;

        // 面板主体 (大尺寸现代悬浮卡片)
        panel.sizeDelta = new Vector2(900f, 560f);
        Image panelImage = panel.GetComponent<Image>();
        if (panelImage != null)
        {
            panelImage.sprite = ProceduralUiSprites.GetRoundedRectSprite(28f);
            panelImage.type = Image.Type.Sliced;
            panelImage.color = colorPanelBg;
        }

        // 顶部品牌与状态栏 (Header Bar)
        BuildHeader(panel);
        emergencyBanner = Background(panel, "EmergencyStopBanner",
            new Vector2(0f, 330f), new Vector2(846f, 90f));
        emergencyBanner.GetComponent<Image>().color = new Color(0.55f, 0.025f, 0.05f, 0.98f);
        emergencyText = Label(emergencyBanner, "EmergencyStopText", "", Vector2.zero,
            new Vector2(814f, 80f), 24f, TextAlignmentOptions.Center, FontStyles.Bold);
        emergencyText.richText = false;
        emergencyText.enableWordWrapping = true;
        emergencyText.enableAutoSizing = true;
        emergencyText.fontSizeMin = 16f;
        emergencyText.fontSizeMax = 24f;
        emergencyBanner.gameObject.SetActive(false);

        // 主控制行 Row 1 (UDP, 相机, 录制)
        RectTransform row1 = Background(panel, "PrimaryToolbarRow",
            new Vector2(0f, 112f), new Vector2(846f, 172f));
        ConfigureUdpButton(row1, -225f);
        CreateCameraButton(row1, 0f);
        CreateRecordingButton(row1, 225f);

        // 辅助控制行 Row 2 (模式切换, Marker, 复位, 追踪诊断卡片)
        RectTransform row2 = Background(panel, "SecondaryToolbarRow",
            new Vector2(0f, -64f), new Vector2(846f, 126f));
        CreateModeSwitchButton(row2, -350f);
        CreateMarkerButton(row2, -235f);
        CreateRoundButton(row2, "ResetInterfaceButton", "复位", "重置界面位置", -120f, ResetInterface);
        CreateTrackingDiagnosticCard(row2, 170f);

        // 四路相机独立开关与各自帧率
        cameraStreamRow = Background(panel, "CameraStreamToolbarRow",
            new Vector2(0f, -205f), new Vector2(846f, 126f));
        RebuildCameraStreamControls(true);

        InterfaceHelpPanel help = panel.GetComponentInChildren<InterfaceHelpPanel>(true);
        if (help == null)
            help = PlainObject(panel, "InterfaceHelp").AddComponent<InterfaceHelpPanel>();
        help.Initialize(GetChineseFont(), ProceduralUiSprites.GetRoundedRectSprite(24f));
    }

    private void BuildHeader(RectTransform panel)
    {
        // 标题；旧版运行时生成的版本徽标也要隐藏，避免场景中残留。
        GameObject titleObj = PlainObject(panel, "HeaderTitleGroup");
        ConfigureRect(titleObj.GetComponent<RectTransform>(), new Vector2(-335f, 238f), new Vector2(165f, 40f));
        TMP_Text title = Label(titleObj.transform, "Brand", "HC-TELEOP", Vector2.zero,
            new Vector2(165f, 36f), 24f, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
        title.color = colorActiveCyan;
        Transform legacyTag = titleObj.transform.Find("Tag");
        if (legacyTag != null)
            legacyTag.gameObject.SetActive(false);

        // Keep the build version below the title and above the first toolbar row.
        TMP_Text appVersion = Label(titleObj.transform, "AppVersion", "v" + Application.version,
            new Vector2(0f, -27f), new Vector2(165f, 18f), 14f,
            TextAlignmentOptions.MidlineLeft, FontStyles.Normal);
        appVersion.color = colorTextMuted;
        appVersion.overflowMode = TextOverflowModes.Ellipsis;

        ConfigureStatusText(panel);

        // Top row: device information ends 15 px before the help hit area.
        // Connection text has its own non-overlapping area to the left.
        headsetStatusText = Label(panel, "HeadsetStatus", "", Vector2.zero,
            new Vector2(195f, 28f), 15f, TextAlignmentOptions.MidlineRight, FontStyles.Normal);
        RectTransform deviceRect = headsetStatusText.rectTransform;
        deviceRect.anchorMin = deviceRect.anchorMax = Vector2.one;
        deviceRect.pivot = new Vector2(1f, 0.5f);
        deviceRect.anchoredPosition = new Vector2(-98f, -42f);
        deviceRect.sizeDelta = new Vector2(195f, 28f);
        headsetStatusText.color = colorTextMuted;
        headsetStatusText.overflowMode = TextOverflowModes.Ellipsis;
        headsetStatusText.enableAutoSizing = true;
        headsetStatusText.fontSizeMin = 12f;
        headsetStatusText.fontSizeMax = 15f;
        RefreshHeadsetStatus();
    }

    private void RefreshHeadsetStatus()
    {
        if (headsetStatusText == null)
            return;

        // In the editor, do not mistake the development PC battery for the HMD.
        float level = -1f;
        BatteryStatus batteryStatus = BatteryStatus.Unknown;
#if UNITY_ANDROID && !UNITY_EDITOR
        level = SystemInfo.batteryLevel;
        batteryStatus = SystemInfo.batteryStatus;
#endif
        bool known = !float.IsNaN(level) && level >= 0f && level <= 1f;
        int percent = known ? Mathf.RoundToInt(level * 100f) : 0;
        bool charging = batteryStatus == BatteryStatus.Charging;
        string battery = known ? percent + "%" : "--";
        string color = GetHeadsetBatteryColor(known, percent, batteryStatus);
        string chargeLabel = charging ? " · 充电中" :
            batteryStatus == BatteryStatus.Full ? " · 已充满" : string.Empty;
        string nextHeadsetText = DateTime.Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) +
            "  ·  头显 <color=" + color + ">" + battery + chargeLabel + "</color>";
        RuntimeUiFactory.SetTextIfChanged(headsetStatusText, nextHeadsetText);
    }

    internal static string GetHeadsetBatteryColor(bool known, int percent, BatteryStatus status)
    {
        if (!known) return "#ABBFDB";
        if (percent <= 10) return "#FF3852";
        if (percent <= 20) return "#FFBC29";
        return status == BatteryStatus.Charging || status == BatteryStatus.Full ? "#0FF08A" : "#ABBFDB";
    }

    private void ConfigureStatusText(Transform panel)
    {
        if (statusText == null)
            return;

        statusText.transform.SetParent(panel, false);
        RectTransform rect = statusText.rectTransform;
        // Expanded header display area: starts at x=-242 (anchoredPosition.x=208),
        // width 390 ends at x=+148 before headsetStatusText at x=157.
        // Height 48 allows clean multi-line display centered at y=238.
        rect.anchorMin = rect.anchorMax = new Vector2(0f, 0.5f);
        rect.pivot = new Vector2(0f, 0.5f);
        rect.anchoredPosition = new Vector2(208f, 238f);
        rect.sizeDelta = new Vector2(390f, 48f);
        rect.localScale = Vector3.one;
        rect.localRotation = Quaternion.identity;
        // The scene's legacy TMP margins exceed this header area's width.
        // Reset them explicitly or ellipsis can suppress the entire label.
        statusText.margin = Vector4.zero;
        statusText.raycastTarget = false;
        statusText.enableWordWrapping = true;
        statusText.enableAutoSizing = true;
        statusText.fontSizeMin = 12f;
        statusText.fontSizeMax = 16f;
        statusText.alignment = TextAlignmentOptions.MidlineLeft;
        statusText.overflowMode = TextOverflowModes.Ellipsis;
        statusText.color = new Color(0.72f, 0.78f, 0.88f, 1f);
    }

    private void ConfigureUdpButton(Transform row, float x)
    {
        transform.SetParent(row, false);
        ConfigureRect(transform as RectTransform, new Vector2(x, 12f), new Vector2(106f, 106f));

        Image image = GetComponent<Image>();
        SetCircleImage(image);
        udpButton.targetGraphic = image;
        SetButtonColors(udpButton);

        if (buttonText != null)
        {
            buttonText.text = "UDP";
            buttonText.fontSize = 26f;
            buttonText.fontStyle = FontStyles.Bold;
            buttonText.alignment = TextAlignmentOptions.Center;
            buttonText.color = Color.white;
            RectTransform textRect = buttonText.rectTransform;
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = Vector2.zero;
            textRect.offsetMax = Vector2.zero;
            udpIcon = buttonText;
        }

        udpRing = Ring(transform, "UdpRing", 126f, colorOffRed);
        udpRing.transform.SetAsFirstSibling();
        udpCaption = Label(transform, "UdpCaption", "按A开启 (UDP)", new Vector2(0f, -76f),
            new Vector2(150f, 32f), 17f, TextAlignmentOptions.Center, FontStyles.Normal);
    }

    private void CreateCameraButton(Transform row, float x)
    {
        GameObject obj = ButtonObject(row, "CameraCircleButton");
        ConfigureRect(obj.GetComponent<RectTransform>(), new Vector2(x, 12f), new Vector2(106f, 106f));
        SetCircleImage(obj.GetComponent<Image>());

        cameraButton = obj.GetComponent<Button>();
        cameraButton.targetGraphic = obj.GetComponent<Image>();
        SetButtonColors(cameraButton);
        cameraButton.onClick.RemoveAllListeners();
        cameraButton.onClick.AddListener(ToggleCamera);

        cameraIcon = Label(obj.transform, "Icon", "CAM", Vector2.zero, new Vector2(94f, 50f),
            24f, TextAlignmentOptions.Center, FontStyles.Bold);
        cameraRing = Ring(obj.transform, "CameraRing", 126f, colorOffRed);
        cameraRing.transform.SetAsFirstSibling();
        cameraCaption = Label(obj.transform, "Caption", "开启相机", new Vector2(0f, -76f),
            new Vector2(150f, 32f), 17f, TextAlignmentOptions.Center, FontStyles.Normal);
    }

    private void CreateRecordingButton(Transform row, float x)
    {
        GameObject obj = ButtonObject(row, "RecordingCircleButton");
        ConfigureRect(obj.GetComponent<RectTransform>(), new Vector2(x, 12f), new Vector2(106f, 106f));
        SetCircleImage(obj.GetComponent<Image>());

        recButton = obj.GetComponent<Button>();
        recButton.targetGraphic = obj.GetComponent<Image>();
        SetButtonColors(recButton);
        recButton.onClick.RemoveAllListeners();
        recButton.onClick.AddListener(ToggleRecording);

        recIcon = Label(obj.transform, "Icon", "REC", Vector2.zero, new Vector2(94f, 50f),
            24f, TextAlignmentOptions.Center, FontStyles.Bold);
        recRing = Ring(obj.transform, "RecRing", 126f, colorNeutralRing);
        recRing.transform.SetAsFirstSibling();
        recCaption = Label(obj.transform, "Caption", "按X录制 (Y停止)", new Vector2(0f, -76f),
            new Vector2(160f, 32f), 16f, TextAlignmentOptions.Center, FontStyles.Normal);
    }

    private void CreateModeSwitchButton(Transform row, float x)
    {
        GameObject obj = ButtonObject(row, "ModeSwitchButton");
        ConfigureRect(obj.GetComponent<RectTransform>(), new Vector2(x, 4f), new Vector2(76f, 76f));
        SetCircleImage(obj.GetComponent<Image>());

        Button modeButton = obj.GetComponent<Button>();
        modeButton.targetGraphic = obj.GetComponent<Image>();
        SetButtonColors(modeButton);
        modeButton.onClick.RemoveAllListeners();
        modeButton.onClick.AddListener(ToggleInputMode);

        modeSwitchIcon = Label(obj.transform, "Icon", "手柄", Vector2.zero, new Vector2(66f, 40f),
            20f, TextAlignmentOptions.Center, FontStyles.Bold);
        modeSwitchRing = Ring(obj.transform, "ModeSwitchRing", 90f, colorActiveCyan);
        modeSwitchRing.transform.SetAsFirstSibling();
        modeSwitchCaption = Label(obj.transform, "Caption", "切换至手势", new Vector2(0f, -54f),
            new Vector2(112f, 28f), 15f, TextAlignmentOptions.Center, FontStyles.Normal);
    }

    private void CreateMarkerButton(Transform row, float x)
    {
        GameObject obj = ButtonObject(row, "MarkerCircleButton");
        ConfigureRect(obj.GetComponent<RectTransform>(), new Vector2(x, 4f), new Vector2(76f, 76f));
        SetCircleImage(obj.GetComponent<Image>());

        Button markerButton = obj.GetComponent<Button>();
        markerButton.targetGraphic = obj.GetComponent<Image>();
        SetButtonColors(markerButton);
        markerButton.onClick.RemoveAllListeners();
        markerButton.onClick.AddListener(ToggleMarkers);

        Label(obj.transform, "Icon", "XYZ", Vector2.zero, new Vector2(66f, 40f),
            20f, TextAlignmentOptions.Center, FontStyles.Bold);
        markerRing = Ring(obj.transform, "MarkerRing", 90f, colorActiveGreen);
        markerRing.transform.SetAsFirstSibling();
        markerCaption = Label(obj.transform, "Caption", "隐藏 Marker", new Vector2(0f, -54f),
            new Vector2(112f, 28f), 15f, TextAlignmentOptions.Center, FontStyles.Normal);
    }

    private void CreateRoundButton(Transform row, string name, string icon, string caption,
        float x, UnityEngine.Events.UnityAction callback)
    {
        GameObject obj = ButtonObject(row, name);
        ConfigureRect(obj.GetComponent<RectTransform>(), new Vector2(x, 4f), new Vector2(76f, 76f));
        SetCircleImage(obj.GetComponent<Image>());

        Button actionButton = obj.GetComponent<Button>();
        actionButton.targetGraphic = obj.GetComponent<Image>();
        SetButtonColors(actionButton);
        actionButton.onClick.RemoveAllListeners();
        actionButton.onClick.AddListener(callback);

        Label(obj.transform, "Icon", icon, Vector2.zero, new Vector2(66f, 40f),
            20f, TextAlignmentOptions.Center, FontStyles.Bold);
        Ring(obj.transform, "Ring", 90f, colorNeutralRing).transform.SetAsFirstSibling();
        Label(obj.transform, "Caption", caption, new Vector2(0f, -54f), new Vector2(112f, 28f),
            15f, TextAlignmentOptions.Center, FontStyles.Normal);
    }

    private void CreateTrackingDiagnosticCard(Transform row, float x)
    {
        GameObject card = PlainObject(row, "TrackingDiagnosticCard");
        ConfigureRect(card.GetComponent<RectTransform>(), new Vector2(x, 4f), new Vector2(420f, 96f));
        Image cardImg = card.AddComponent<Image>();
        cardImg.sprite = ProceduralUiSprites.GetRoundedRectSprite(16f);
        cardImg.type = Image.Type.Sliced;
        cardImg.color = colorCardBg;

        // 诊断标签
        trackingTitleText = Label(card.transform, "Title", "6-DoF 空间追踪诊断", new Vector2(-95f, 22f), new Vector2(200f, 28f),
            15f, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);

        trackingSummaryText = Label(card.transform, "Summary", "追踪正常", new Vector2(115f, 22f), new Vector2(140f, 28f),
            14f, TextAlignmentOptions.MidlineRight, FontStyles.Normal);

        // 设备状态 Pill Badges (头显 / 左手 / 右手)
        CreateTrackingPill(card.transform, "HmdPill", "头显", -132f, -16f, out headStatusDot, out _);
        CreateTrackingPill(card.transform, "LeftPill", "左手", 0f, -16f, out leftStatusDot, out leftPillLabel);
        CreateTrackingPill(card.transform, "RightPill", "右手", 132f, -16f, out rightStatusDot, out rightPillLabel);
    }

    private void CreateTrackingPill(Transform parent, string name, string label, float x, float y, out Image dot, out TMP_Text labelText)
    {
        GameObject pill = PlainObject(parent, name);
        ConfigureRect(pill.GetComponent<RectTransform>(), new Vector2(x, y), new Vector2(116f, 36f));
        Image pillImg = pill.AddComponent<Image>();
        pillImg.sprite = ProceduralUiSprites.GetRoundedRectSprite(10f);
        pillImg.type = Image.Type.Sliced;
        pillImg.color = new Color(0.16f, 0.20f, 0.28f, 0.9f);

        // 状态指示圆点
        GameObject dotObj = PlainObject(pill.transform, "StatusDot");
        ConfigureRect(dotObj.GetComponent<RectTransform>(), new Vector2(-36f, 0f), new Vector2(14f, 14f));
        dot = dotObj.AddComponent<Image>();
        dot.sprite = ProceduralUiSprites.GetCircleSprite();
        dot.color = colorWarningAmber;

        labelText = Label(pill.transform, "Label", label, new Vector2(14f, 0f), new Vector2(66f, 28f),
            15f, TextAlignmentOptions.MidlineLeft, FontStyles.Normal);
    }

    private RectTransform Background(Transform parent, string name, Vector2 position, Vector2 size)
    {
        GameObject obj = RuntimeUiFactory.FindOrCreate(parent, name,
            typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));

        RectTransform rect = obj.GetComponent<RectTransform>();
        ConfigureRect(rect, position, size);
        Image image = obj.GetComponent<Image>();
        image.sprite = ProceduralUiSprites.GetRoundedRectSprite(20f);
        image.type = Image.Type.Sliced;
        image.color = colorRowBg;
        image.raycastTarget = false;
        rect.SetAsFirstSibling();
        return rect;
    }

    private GameObject PlainObject(Transform parent, string name)
    {
        return RuntimeUiFactory.FindOrCreate(parent, name, typeof(RectTransform));
    }

    private GameObject ButtonObject(Transform parent, string name)
    {
        return RuntimeUiFactory.FindOrCreate(parent, name, typeof(RectTransform),
            typeof(CanvasRenderer), typeof(Image), typeof(Button));
    }

    private TMP_FontAsset chineseFontAsset;

    private TMP_FontAsset GetChineseFont()
    {
        if (chineseFontAsset != null)
            return chineseFontAsset;

        if (statusText != null && statusText.font != null)
            chineseFontAsset = statusText.font;
        else if (buttonText != null && buttonText.font != null)
            chineseFontAsset = buttonText.font;
        else if (TMP_Settings.defaultFontAsset != null)
            chineseFontAsset = TMP_Settings.defaultFontAsset;

        return chineseFontAsset;
    }

    private TMP_Text Label(Transform parent, string name, string text, Vector2 position,
        Vector2 size, float fontSize, TextAlignmentOptions alignment, FontStyles style)
    {
        GameObject obj = RuntimeUiFactory.FindOrCreate(parent, name,
            typeof(RectTransform), typeof(CanvasRenderer), typeof(TextMeshProUGUI));

        ConfigureRect(obj.GetComponent<RectTransform>(), position, size);
        return RuntimeUiFactory.ConfigureLabel(
            obj.GetComponent<TMP_Text>(),
            GetChineseFont(),
            text,
            fontSize,
            style,
            alignment,
            Color.white);
    }

    private Image Ring(Transform parent, string name, float size, Color color)
    {
        GameObject obj = RuntimeUiFactory.FindOrCreate(parent, name,
            typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));

        ConfigureRect(obj.GetComponent<RectTransform>(), Vector2.zero, new Vector2(size, size));
        Image image = obj.GetComponent<Image>();
        image.sprite = ProceduralUiSprites.GetRingSprite();
        image.type = Image.Type.Simple;
        image.preserveAspect = true;
        image.color = color;
        image.raycastTarget = false;
        return image;
    }

    private static void ConfigureRect(RectTransform rect, Vector2 position, Vector2 size)
    {
        RuntimeUiFactory.ConfigureCenteredRect(rect, position, size);
    }

    private void SetCircleImage(Image image)
    {
        if (image == null)
            return;
        image.sprite = ProceduralUiSprites.GetCircleSprite();
        image.type = Image.Type.Simple;
        image.preserveAspect = true;
        image.color = colorButtonBg;
    }

    private void SetButtonColors(Button target)
    {
        ColorBlock colors = target.colors;
        colors.normalColor = colorButtonBg;
        colors.highlightedColor = new Color(0.24f, 0.28f, 0.38f, 1f);
        colors.pressedColor = new Color(0.10f, 0.12f, 0.16f, 1f);
        colors.selectedColor = colors.highlightedColor;
        colors.disabledColor = new Color(0.10f, 0.13f, 0.18f, 0.65f);
        colors.colorMultiplier = 1f;
        colors.fadeDuration = 0.1f;
        target.colors = colors;
    }

    private ControllerVisualState EnsureControllerVisualState()
    {
        ControllerVisualState state = FindObjectOfType<ControllerVisualState>(true);
        ControllerPoseReader reader = FindObjectOfType<ControllerPoseReader>(true);
        if (state == null && reader != null)
            state = reader.gameObject.AddComponent<ControllerVisualState>();
        if (state != null && reader != null)
            state.Configure(reader.leftController, reader.rightController);
        return state;
    }

    private void RebuildCameraStreamControls(bool force = false)
    {
        if (cameraStreamRow == null)
            return;

        bool cameraDisabled = multiCameraManager != null &&
            multiCameraManager.IsCameraProjectionDisabled;
        string[] streamIds = multiCameraManager != null
            ? multiCameraManager.StreamIds
            : Array.Empty<string>();
        string signature = (cameraDisabled ? "DISABLED|" : "ACTIVE|") +
            string.Join("|", streamIds);
        if (!force && signature == cameraStreamSignature)
            return;

        cameraStreamSignature = signature;
        cameraStreamRings.Clear();
        cameraStreamValues.Clear();
        cameraStreamCaptions.Clear();

        for (int index = cameraStreamRow.childCount - 1; index >= 0; index--)
            Destroy(cameraStreamRow.GetChild(index).gameObject);

        Label(cameraStreamRow, "CameraStripTitle", "相机窗口",
            new Vector2(-365f, 36f), new Vector2(100f, 28f),
            15f, TextAlignmentOptions.MidlineLeft, FontStyles.Bold).color =
            colorTextMuted;

        if (streamIds.Length == 0)
        {
            string emptyMessage = cameraDisabled
                ? "控制台未开启视频投射"
                : "正在发现相机…";
            Label(cameraStreamRow, "WaitingForStreams", emptyMessage,
                Vector2.zero, new Vector2(420f, 34f), 17f,
                TextAlignmentOptions.Center, FontStyles.Normal).color =
                colorTextMuted;
            return;
        }

        int shownCount = Mathf.Min(4, streamIds.Length);
        float spacing = 180f;
        float startX = -spacing * (shownCount - 1) * 0.5f;
        for (int index = 0; index < shownCount; index++)
        {
            string streamId = streamIds[index];
            string displayName = multiCameraManager.GetStreamDisplayName(streamId);
            string shortName = GetShortCameraName(streamId, displayName);

            GameObject obj = ButtonObject(
                cameraStreamRow,
                "CameraStreamButton_" + streamId);
            ConfigureRect(obj.GetComponent<RectTransform>(),
                new Vector2(startX + index * spacing, 12f),
                new Vector2(68f, 68f));
            SetCircleImage(obj.GetComponent<Image>());

            Button button = obj.GetComponent<Button>();
            button.targetGraphic = obj.GetComponent<Image>();
            SetButtonColors(button);
            button.onClick.RemoveAllListeners();
            button.onClick.AddListener(() =>
            {
                if (multiCameraManager != null)
                    multiCameraManager.ToggleStream(streamId);
                RefreshPanel();
            });

            Label(obj.transform, "Name", shortName,
                new Vector2(0f, 13f), new Vector2(58f, 22f), 13f,
                TextAlignmentOptions.Center, FontStyles.Bold).color =
                colorTextMuted;
            TMP_Text fpsValue = Label(obj.transform, "Fps", "--",
                new Vector2(0f, -10f), new Vector2(58f, 28f), 20f,
                TextAlignmentOptions.Center, FontStyles.Bold);
            Image ring = Ring(obj.transform, "Ring", 82f, colorNeutralRing);
            ring.transform.SetAsFirstSibling();
            TMP_Text caption = Label(obj.transform, "Caption", "显示",
                new Vector2(0f, -48f), new Vector2(150f, 26f), 15f,
                TextAlignmentOptions.Center, FontStyles.Normal);

            cameraStreamRings[streamId] = ring;
            cameraStreamValues[streamId] = fpsValue;
            cameraStreamCaptions[streamId] = caption;
        }
    }

    private static string GetShortCameraName(string streamId, string displayName)
    {
        string id = (streamId ?? string.Empty).ToLowerInvariant();
        if (id.Contains("head")) return "头部";
        if (id.Contains("over") || id.Contains("top")) return "俯视";
        if (id.Contains("left")) return "左腕";
        if (id.Contains("right")) return "右腕";
        if (!string.IsNullOrEmpty(displayName))
            return displayName.Length > 4
                ? displayName.Substring(0, 4)
                : displayName;
        return "CAM";
    }

    private void RefreshCameraStreamControls()
    {
        RebuildCameraStreamControls();
        if (multiCameraManager == null)
            return;

        foreach (string streamId in multiCameraManager.StreamIds)
        {
            bool visible = multiCameraManager.IsStreamVisible(streamId);
            bool connected = multiCameraManager.IsStreamConnected(streamId);
            float fps = multiCameraManager.GetStreamFps(streamId);

            if (cameraStreamRings.TryGetValue(streamId, out Image ring))
                ring.color = !visible
                    ? colorNeutralRing
                    : connected ? colorActiveCyan : colorWarningAmber;
            if (cameraStreamValues.TryGetValue(streamId, out TMP_Text value))
            {
                RuntimeUiFactory.SetTextIfChanged(value, fps > 0f ? fps.ToString("F0") : "--");
                value.color = connected ? colorActiveCyan : Color.white;
            }
            if (cameraStreamCaptions.TryGetValue(streamId, out TMP_Text caption))
                RuntimeUiFactory.SetTextIfChanged(caption, visible ? "点击隐藏" : "点击显示");
        }
    }

    private void ToggleCamera()
    {
        EnsureMultiCameraManager();
        if (multiCameraManager != null)
        {
            multiCameraManager.ToggleAllVisible();
        }
        else
        {
            if (videoViewer == null)
                videoViewer = FindObjectOfType<CameraFrameViewer>(true);
            if (videoViewer != null)
                videoViewer.SetWindowVisible(!videoViewer.IsWindowVisible);
        }
        RefreshPanel();
    }

    private void EnsureMultiCameraManager()
    {
        if (multiCameraManager == null)
            multiCameraManager = FindObjectOfType<MultiCameraDisplayManager>(true);
        if (videoViewer == null)
            videoViewer = FindObjectOfType<CameraFrameViewer>(true);

        if (multiCameraManager == null && videoViewer != null)
            multiCameraManager = gameObject.AddComponent<MultiCameraDisplayManager>();

        if (multiCameraManager != null &&
            (multiCameraManager.templateViewer != videoViewer ||
             multiCameraManager.poseSender != poseSender))
        {
            multiCameraManager.Configure(videoViewer, poseSender);
        }
    }

    private void ToggleMarkers()
    {
        if (visualState == null)
            visualState = EnsureControllerVisualState();
        if (visualState != null)
            visualState.SetMarkersVisible(!visualState.MarkersRequested);
        RefreshPanel();
    }

    private void ToggleRecording()
    {
        // 界面点击按钮提示
        if (poseSender != null && poseSender.IsRecording)
        {
            Debug.Log("[VR Teleop] 请按左手柄 Y 键停止录制");
        }
        else
        {
            Debug.Log("[VR Teleop] 请按左手柄 X 键开始录制");
        }
    }

    private void ResetInterface()
    {
        InterfaceLayoutResetService.RequestReset("interface button");
    }

    private void OnEnable()
    {
        headsetStatusRefreshTimer = 0f;
        RefreshHeadsetStatus();
        if (udpButton != null)
            udpButton.onClick.AddListener(ToggleUdp);
        if (poseSender != null)
        {
            poseSender.TransmissionStateChanged += OnTransmissionChanged;
            poseSender.NetworkStatusChanged += RefreshPanel;
            poseSender.RecordingStateChanged += OnRecordingChanged;
            poseSender.InputModeChanged += OnInputModeChanged;
        }
    }

    private void Start()
    {
        if (poseSender == null)
        {
            Debug.LogError("UdpPoseSender is not assigned.");
            if (udpButton != null)
                udpButton.interactable = false;
            return;
        }
        RefreshPanel();
    }

    private void Update()
    {
        // Device information remains available when UDP is off or unassigned.
        headsetStatusRefreshTimer += Time.unscaledDeltaTime;
        if (headsetStatusRefreshTimer >= 1f)
        {
            headsetStatusRefreshTimer = 0f;
            RefreshHeadsetStatus();
        }
        refreshTimer += Time.unscaledDeltaTime;
        if (refreshTimer >= statusRefreshInterval)
        {
            refreshTimer = 0f;
            RefreshPanel();
        }
    }

    private void OnDisable()
    {
        if (udpButton != null)
            udpButton.onClick.RemoveListener(ToggleUdp);
        if (poseSender != null)
        {
            poseSender.TransmissionStateChanged -= OnTransmissionChanged;
            poseSender.NetworkStatusChanged -= RefreshPanel;
            poseSender.RecordingStateChanged -= OnRecordingChanged;
            poseSender.InputModeChanged -= OnInputModeChanged;
        }
    }

    private void ToggleInputMode()
    {
        poseSender?.ToggleInputMode();
        RefreshPanel();
    }

    private void OnInputModeChanged(TeleopInputMode _)
    {
        RefreshPanel();
    }

    private void ToggleUdp()
    {
        if (poseSender != null && poseSender.IsOccupiedByOther && !poseSender.IsTransmissionEnabled)
        {
            Debug.LogWarning("[VR Teleop] 中间件已被其他头显占用，无法开启 UDP！");
            return;
        }
        poseSender?.ToggleTransmission();
    }

    private void OnTransmissionChanged(bool value)
    {
        RefreshPanel();
    }

    private void OnRecordingChanged(bool recording, string info)
    {
        RefreshPanel();
    }

    private void RefreshPanel()
    {
        if (poseSender == null)
            return;

        if (videoViewer == null)
            videoViewer = FindObjectOfType<CameraFrameViewer>(true);
        EnsureMultiCameraManager();
        if (visualState == null)
            visualState = EnsureControllerVisualState();

        // 1. 顶部网络与录制状态
        if (statusText != null)
        {
            string pc;
            if (string.IsNullOrEmpty(poseSender.ReceiverAddress))
            {
                pc = "<color=#FFB826>未连接</color>";
            }
            else if (poseSender.IsOccupiedByOther)
            {
                pc = poseSender.ReceiverAddress + "   <color=#FF3852>[被占用: " + poseSender.OccupiedPeerIp + "]</color>";
            }
            else
            {
                pc = "<color=#00E676>" + poseSender.ReceiverAddress + "</color>";
            }
            string recInfo = "";
            if (poseSender.IsRecording)
            {
                float elapsed = Time.realtimeSinceStartup - poseSender.RecordingStartTime;
                int min = (int)elapsed / 60;
                int sec = (int)elapsed % 60;
                recInfo = string.Format("   <color=#FF3852>[● 录制中 {0:D2}:{1:D2}]</color>", min, sec);
            }
            else if (!string.IsNullOrEmpty(poseSender.LastRecordingMessage))
            {
                recInfo = "   <color=#00C7FF>[" + poseSender.LastRecordingMessage + "]</color>";
            }
            string replayInfo = "";
            if (poseSender.ReplayRequiresReset)
            {
                replayInfo = "   <color=#FFB826>[重放结束，请按 A 恢复遥操作]</color>";
            }
            else if (poseSender.ReplayState == "playing")
            {
                replayInfo = "   <color=#B388FF>[重放中]</color>";
            }
            else if (poseSender.ReplayState == "paused")
            {
                replayInfo = "   <color=#FFB826>[重放已暂停]</color>";
            }
            bool canChooseSource = poseSender.DeviceSources.Length > 1 ||
                (poseSender.DeviceSources.Length == 1 && !poseSender.HasReceiver);
            if (!poseSender.HasReceiver) pc = "<color=#FFB826>" +
                (poseSender.DeviceSources.Length > 1 ? "请选择设备源" : "正在发现设备源") + "</color>";
            // Keep the dropdown affordance at the start so long status messages
            // cannot ellipsize away the only visible source-selection hint.
            RuntimeUiFactory.SetTextIfChanged(statusText, canChooseSource
                ? "选择设备源 ▾  " + pc + "\nPICO  " + poseSender.LocalIpAddress + recInfo + replayInfo
                : "PICO  " + poseSender.LocalIpAddress + "  ⇄  PC  " + pc + recInfo + replayInfo);
            if (cachedSourceSelector == null)
            {
                cachedSourceSelector = statusText.GetComponent<DeviceSourceSelector>();
                if (cachedSourceSelector == null)
                    cachedSourceSelector = statusText.gameObject.AddComponent<DeviceSourceSelector>();
            }
            cachedSourceSelector.Configure(poseSender, statusText.transform.parent as RectTransform);
        }

        // 2. UDP 传输控制状态
        bool emergencyStopped = poseSender.IsEmergencyStopped;
        bool isOccupied = poseSender.IsOccupiedByOther && !poseSender.IsTransmissionEnabled;
        if (emergencyBanner != null)
            emergencyBanner.gameObject.SetActive(emergencyStopped);
        if (emergencyText != null && emergencyStopped)
            RuntimeUiFactory.SetTextIfChanged(emergencyText, "急停：" + poseSender.EmergencyStopMessage
                + "\n" + (poseSender.HasReceiver ? "排除故障后按 A 恢复，等待中间件确认" : "连接已断开，等待中间件重新连接并确认恢复"));
        Color udpColor = emergencyStopped ? colorActiveRed : isOccupied ? colorOffRed : !poseSender.IsTransmissionEnabled
            ? colorOffRed : poseSender.HasReceiver ? colorActiveGreen : colorWarningAmber;
        bool handMode = poseSender.IsHandMode;
        if (udpRing != null) udpRing.color = udpColor;
        if (udpCaption != null)
        {
            string handEnabledLabel = poseSender.IsHandHomeRecentlyTriggered
                ? "回零已触发 (5008)"
                : (poseSender.IsHandHomeHolding
                ? "合掌回零中..."
                : (poseSender.IsHandArmFollowArmed
                ? "松开切换跟随"
                : (poseSender.IsHandArmFollowEnabled ? "跟随中 (5008)" : "待跟随·握拳松开/合掌回零")));
            string defaultToggleText = handMode
                ? (poseSender.IsTransmissionEnabled ? handEnabledLabel : "开启手势 (5008)")
                : (poseSender.IsTransmissionEnabled ? "按B关闭 (UDP)" : "按A开启 (UDP)");
            RuntimeUiFactory.SetTextIfChanged(udpCaption, emergencyStopped ? "已急停 / 按A恢复" : isOccupied ? "被占用 / 无法开启" : defaultToggleText);
            udpCaption.color = emergencyStopped || isOccupied ? colorActiveRed : Color.white;
        }
        if (udpIcon != null)
        {
            RuntimeUiFactory.SetTextIfChanged(udpIcon, emergencyStopped ? "急停" : isOccupied ? "占用" : (handMode ? "手UDP" : "UDP"));
            udpIcon.color = emergencyStopped || isOccupied ? colorActiveRed : poseSender.IsTransmissionEnabled ? colorActiveGreen : Color.white;
        }

        // 3. CAM 相机控制状态
        bool cameraDisabled = multiCameraManager != null &&
            multiCameraManager.IsCameraProjectionDisabled;
        int cameraCount = multiCameraManager != null
            ? multiCameraManager.CameraCount
            : (videoViewer != null ? 1 : 0);
        int connectedCameras = multiCameraManager != null
            ? multiCameraManager.ConnectedCount
            : (videoViewer != null && videoViewer.IsVideoConnected ? 1 : 0);
        bool cameraVisible = multiCameraManager != null
            ? multiCameraManager.AllVisible
            : videoViewer != null && videoViewer.IsWindowVisible;
        bool cameraConnected = connectedCameras > 0;
        Color camColor = cameraDisabled
            ? colorNeutralRing
            : cameraConnected ? colorActiveCyan : cameraVisible ? colorWarningAmber : colorOffRed;
        if (cameraButton != null)
            cameraButton.interactable = !cameraDisabled;
        if (cameraRing != null) cameraRing.color = camColor;
        if (cameraCaption != null)
        {
            RuntimeUiFactory.SetTextIfChanged(cameraCaption, cameraDisabled
                ? "投射未开启"
                : cameraVisible
                    ? "关闭 " + Mathf.Max(cameraCount, 1) + " 路相机"
                    : "开启 " + Mathf.Max(cameraCount, 1) + " 路相机");
            cameraCaption.color = cameraDisabled ? colorTextMuted : Color.white;
        }
        if (cameraIcon != null)
            cameraIcon.color = cameraDisabled ? colorTextMuted : (cameraConnected ? colorActiveCyan : Color.white);
        RefreshCameraStreamControls();

        // 4. REC 数据集录制控制状态 (呼吸灯与计时)
        if (recRing != null && recCaption != null && recIcon != null)
        {
            if (poseSender.IsRecording)
            {
                float elapsed = Time.realtimeSinceStartup - poseSender.RecordingStartTime;
                int min = (int)elapsed / 60;
                int sec = (int)elapsed % 60;
                RuntimeUiFactory.SetTextIfChanged(recCaption, string.Format("● 录制中 {0:D2}:{1:D2}", min, sec));
                recCaption.color = colorActiveRed;

                // 呼吸闪烁红环
                float pulse = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 5f);
                recRing.color = Color.Lerp(new Color(0.6f, 0.1f, 0.15f, 0.8f), colorActiveRed, pulse);
                recIcon.color = colorActiveRed;
            }
            else
            {
                RuntimeUiFactory.SetTextIfChanged(recCaption, "按X录制 (Y停止)");
                recCaption.color = colorTextMuted;
                recRing.color = colorNeutralRing;
                recIcon.color = Color.white;
            }
        }

        // 5. 模式切换与 XYZ Marker 状态
        if (modeSwitchRing != null)
            modeSwitchRing.color = handMode ? colorActiveGreen : colorActiveCyan;
        if (modeSwitchIcon != null)
        {
            RuntimeUiFactory.SetTextIfChanged(modeSwitchIcon, handMode ? "手势" : "手柄");
            modeSwitchIcon.color = handMode ? colorActiveGreen : colorActiveCyan;
        }
        if (modeSwitchCaption != null)
            RuntimeUiFactory.SetTextIfChanged(modeSwitchCaption, handMode ? "切换至手柄" : "切换至手势");

        bool markers = visualState == null || visualState.MarkersRequested;
        if (markerRing != null) markerRing.color = !handMode && markers ? colorActiveGreen : colorNeutralRing;
        if (markerCaption != null)
            RuntimeUiFactory.SetTextIfChanged(markerCaption, handMode ? "手势模式隐藏" : (markers ? "隐藏 Marker" : "显示 Marker"));

        // 6. 空间设备追踪诊断 (独立状态灯)
        if (trackingTitleText != null)
            RuntimeUiFactory.SetTextIfChanged(trackingTitleText, handMode ? "26-关节手势追踪诊断" : "6-DoF 空间追踪诊断");
        if (leftPillLabel != null)
            RuntimeUiFactory.SetTextIfChanged(leftPillLabel, handMode ? "左手势" : "左手");
        if (rightPillLabel != null)
            RuntimeUiFactory.SetTextIfChanged(rightPillLabel, handMode ? "右手势" : "右手");

        if (headStatusDot != null)
            headStatusDot.color = poseSender.headTracked ? colorActiveGreen : colorWarningAmber;
        if (leftStatusDot != null)
            leftStatusDot.color = poseSender.leftTracked ? colorActiveGreen : colorWarningAmber;
        if (rightStatusDot != null)
            rightStatusDot.color = poseSender.rightTracked ? colorActiveGreen : colorWarningAmber;

        if (trackingSummaryText != null)
        {
            bool allGood = poseSender.headTracked && poseSender.leftTracked && poseSender.rightTracked;
            RuntimeUiFactory.SetTextIfChanged(trackingSummaryText, allGood ? "<color=#0FF08A>全部正常</color>" : "<color=#FFBC29>部分未追踪</color>");
        }
    }
}
