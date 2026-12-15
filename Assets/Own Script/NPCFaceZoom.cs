using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.Interactables;
using UnityEngine.XR.Interaction.Toolkit.UI;

// A live view of the existing animated mesh. This component owns no session data.
public class NPCFaceZoom : MonoBehaviour
{
    [SerializeField] private InteractionManager interactionManager;
    [SerializeField, Min(0.3f)] private float panelDistance = 1.3f;
    [Tooltip("Metres above eye level when the panel opens.")]
    [SerializeField] private float panelOpeningHeight;
    [SerializeField, Min(0.1f)] private float faceDistance = 0.65f;
    [Tooltip("Vertical offset in metres for the portrait camera and its framing centre.")]
    [SerializeField] private float framingHeightOffset;
    [Tooltip("Camera height above the framing centre in metres.")]
    [SerializeField] private float portraitCameraLift;
    [Tooltip("Horizontal angle around the NPC's face, in degrees.")]
    [SerializeField, Range(-45f, 45f)] private float portraitYaw;
    [SerializeField, Range(15f, 60f)] private float fieldOfView = 32f;
    [Tooltip("NPCs framed from their own animated eye or head bones.")]
    [SerializeField] private List<NPCEmotionController> boneFramedNpcs = new();
    private Transform focusHead, leftEye, rightEye;
    private GameObject panel;
    private Camera faceCamera;
    private RenderTexture feed;
    private Camera playerCamera;
    private RawImage screen;
    private NPCEmotionController viewedNpc;
    private readonly List<(NPCEmotionController npc, string label)> choices = new();
    private readonly List<Button> choiceButtons = new();

    private void AddChoice(NPCEmotionController npc, string label)
    {
        if (npc == null || npc.HeadMesh == null || choices.Exists(choice => choice.npc == npc)) return;
        choices.Add((npc, string.IsNullOrWhiteSpace(label) ? npc.name : label));
    }

    private void CollectChoices()
    {
        var hall = interactionManager.GetComponent<HallNPCRealismScreen>();
        if (hall != null)
        {
            AddChoice(hall.Judge, "Judge");
            AddChoice(hall.AudienceA, "Audience A");
            AddChoice(hall.AudienceB, "Audience B");
        }
        foreach (var persona in interactionManager.RoomNPCs)
        {
            if (persona == null) continue;
            AddChoice(persona.GetComponentInParent<NPCEmotionController>() ??
                persona.GetComponentInChildren<NPCEmotionController>(), persona.characterName);
        }
    }

    private void ViewNpc(NPCEmotionController npc)
    {
        viewedNpc = npc;
        focusHead = leftEye = rightEye = null;
        if (npc != null && boneFramedNpcs.Contains(npc))
        {
            var rig = npc.GetComponentInParent<Animator>() ?? npc.GetComponentInChildren<Animator>();
            if (rig != null && rig.isHuman)
            {
                focusHead = rig.GetBoneTransform(HumanBodyBones.Head);
                leftEye = rig.GetBoneTransform(HumanBodyBones.LeftEye);
                rightEye = rig.GetBoneTransform(HumanBodyBones.RightEye);
            }
        }
        for (int i = 0; i < choiceButtons.Count; i++)
            choiceButtons[i].interactable = choices[i].npc != viewedNpc;
    }

    public void OpenFaceZoom()
    {
        if (interactionManager == null)
            foreach (var root in gameObject.scene.GetRootGameObjects())
            {
                interactionManager = root.GetComponentInChildren<InteractionManager>();
                if (interactionManager != null) break;
            }
        playerCamera = Camera.main;
        if (playerCamera == null || interactionManager == null ||
            interactionManager.CurrentEmotionController == null ||
            interactionManager.CurrentEmotionController.HeadMesh == null)
        {
            Debug.LogError("[NPC Face Zoom] Main camera or conversation NPC head mesh is missing.", this);
            return;
        }
        if (panel == null)
        {
            CollectChoices();
            CreateViewer();
        }
        ViewNpc(interactionManager.CurrentEmotionController);
        Vector3 forward = Vector3.ProjectOnPlane(playerCamera.transform.forward, Vector3.up).normalized;
        if (forward.sqrMagnitude < 0.01f) forward = playerCamera.transform.forward;
        panel.transform.SetPositionAndRotation(
            playerCamera.transform.position + forward * panelDistance + Vector3.up * panelOpeningHeight,
            Quaternion.LookRotation(forward, Vector3.up));
        panel.SetActive(true);
        UpdateFaceCamera();
    }

    public void CloseFaceZoom()
    {
        if (panel != null) panel.SetActive(false);
        if (faceCamera != null) faceCamera.enabled = false;
    }

    private void CreateViewer()
    {
        feed = new RenderTexture(1024, 1024, 24, RenderTextureFormat.ARGB32);
        feed.name = "NPC Face Live Feed";
        feed.Create();
        var cameraObject = new GameObject("NPC Face Zoom Camera", typeof(Camera));
        cameraObject.transform.SetParent(transform, false);
        faceCamera = cameraObject.GetComponent<Camera>();
        faceCamera.enabled = false;
        faceCamera.stereoTargetEye = StereoTargetEyeMask.None;
        faceCamera.targetTexture = feed;
        faceCamera.fieldOfView = fieldOfView;
        faceCamera.nearClipPlane = 0.02f;
        faceCamera.farClipPlane = 20f;
        faceCamera.clearFlags = CameraClearFlags.SolidColor;
        faceCamera.backgroundColor = new Color(0.025f, 0.035f, 0.055f);
        // Exclude the world-space UI so the monitor cannot capture itself.
        faceCamera.cullingMask = playerCamera.cullingMask & ~(1 << 5);

        panel = new GameObject("NPC Face Zoom Panel", typeof(RectTransform), typeof(Canvas),
            typeof(TrackedDeviceGraphicRaycaster), typeof(GraphicRaycaster));
        panel.layer = 5;
        panel.SetActive(false);
        UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(panel, gameObject.scene);
        var canvas = panel.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.worldCamera = playerCamera;
        var rect = panel.GetComponent<RectTransform>();
        rect.sizeDelta = new Vector2(800, 900);
        rect.localScale = Vector3.one * 0.001f;

        var background = MakeRect("Monitor Frame", panel.transform, new Vector2(800, 900), Vector2.zero);
        background.gameObject.AddComponent<Image>().color = new Color(0.02f, 0.025f, 0.045f, 0.98f);
        var display = MakeRect("Live Face", panel.transform, new Vector2(760, 760), new Vector2(0, 45));
        screen = display.gameObject.AddComponent<RawImage>();
        screen.texture = feed;
        screen.raycastTarget = false;
        if (choices.Count > 1)
        {
            display.sizeDelta = new Vector2(666, 666);
            display.anchoredPosition = Vector2.zero;
            float width = 760f / choices.Count;
            for (int i = 0; i < choices.Count; i++)
            {
                var (npc, caption) = choices[i];
                var tab = MakeRect(caption, panel.transform, new Vector2(width - 8f, 78f),
                    new Vector2(-380f + (i + .5f) * width, 386f));
                var image = tab.gameObject.AddComponent<Image>();
                image.color = new Color(.16f, .35f, .54f);
                var select = tab.gameObject.AddComponent<Button>();
                select.targetGraphic = image;
                select.onClick.AddListener(() => ViewNpc(npc));
                choiceButtons.Add(select);
                var text = MakeRect("Label", tab, tab.sizeDelta, Vector2.zero)
                    .gameObject.AddComponent<TextMeshProUGUI>();
                text.text = caption;
                text.fontSize = 32;
                text.alignment = TextAlignmentOptions.Center;
                text.raycastTarget = false;
            }
        }
        var exit = MakeRect("Exit NPC Face", panel.transform, new Vector2(520, 80), new Vector2(0, -380));
        var buttonImage = exit.gameObject.AddComponent<Image>();
        buttonImage.color = Color.white;
        var button = exit.gameObject.AddComponent<Button>();
        button.targetGraphic = buttonImage;
        var source = GetComponent<Button>();
        if (source != null) button.colors = source.colors;
        var exitColors = button.colors;
        exitColors.normalColor = Color.black;
        button.colors = exitColors;
        button.onClick.AddListener(CloseFaceZoom);
        var labelRect = MakeRect("Label", exit, new Vector2(500, 70), Vector2.zero);
        var label = labelRect.gameObject.AddComponent<TextMeshProUGUI>();
        var sourceLabel = GetComponentInChildren<TMP_Text>();
        if (sourceLabel != null) label.font = sourceLabel.font;
        label.text = "Exit NPC Face";
        label.fontSize = 32;
        label.alignment = TextAlignmentOptions.Center;
        label.color = Color.white;
        label.raycastTarget = false;

        // Only the strip below Exit is grabbable; the buttons keep their UI ray targets.
        var strip = MakeRect("Move panel", panel.transform, new Vector2(800, 54), new Vector2(0, -477));
        strip.gameObject.AddComponent<Image>().raycastTarget = false;
        var handle = MakeRect("Grip", strip, new Vector2(610, 23), Vector2.zero);
        var grip = handle.gameObject.AddComponent<Image>();
        grip.color = new Color32(47, 91, 153, 255);
        grip.raycastTarget = false;
        var hit = strip.gameObject.AddComponent<BoxCollider>();
        hit.size = new Vector3(800, 54, 30);
        var body = panel.AddComponent<Rigidbody>();
        body.isKinematic = true;
        body.useGravity = false;
        var grab = panel.AddComponent<XRGrabInteractable>();
        grab.colliders.Add(hit);
        grab.useDynamicAttach = true;
        grab.throwOnDetach = false;
        interactionManager.RegisterNpcFacePanelGrab(grab);
    }

    private static RectTransform MakeRect(string name, Transform parent, Vector2 size, Vector2 position)
    {
        var item = new GameObject(name, typeof(RectTransform));
        item.layer = 5;
        var rect = item.GetComponent<RectTransform>();
        rect.SetParent(parent, false);
        rect.sizeDelta = size;
        rect.anchoredPosition = position;
        return rect;
    }

    private void LateUpdate()
    {
        if (panel != null && panel.activeSelf) UpdateFaceCamera();
    }

    private void UpdateFaceCamera()
    {
        var controller = viewedNpc;
        var head = controller != null ? controller.HeadMesh : null;
        if (head == null || !head.gameObject.activeInHierarchy)
        {
            faceCamera.enabled = false;
            screen.enabled = false;
            return;
        }
        screen.enabled = true;
        Vector3 target = head.bounds.center;
        if (focusHead != null)
            target = leftEye != null && rightEye != null
                ? (leftEye.position + rightEye.position) * .5f - Vector3.up * .025f
                : focusHead.position + Vector3.up * .085f;
        target += Vector3.up * framingHeightOffset;
        Vector3 towardPlayer = Vector3.ProjectOnPlane(
            playerCamera.transform.position - target, Vector3.up).normalized;
        if (focusHead != null)
        {
            // Frame this portrait from the student's front even when the player stands to one side.
            Vector3 front = leftEye != null && rightEye != null
                ? Vector3.Cross(rightEye.position - leftEye.position, Vector3.up)
                : controller.transform.forward;
            if (front.sqrMagnitude > .000001f) towardPlayer = front.normalized;
        }
        if (towardPlayer.sqrMagnitude < 0.01f) towardPlayer = controller.transform.forward;
        towardPlayer = Quaternion.AngleAxis(portraitYaw, Vector3.up) * towardPlayer;
        faceCamera.transform.position = target + towardPlayer * faceDistance + Vector3.up * portraitCameraLift;
        faceCamera.transform.LookAt(target, Vector3.up);
        faceCamera.enabled = true;
    }

    private void OnDisable() => CloseFaceZoom();

    private void OnDestroy()
    {
        if (faceCamera != null) faceCamera.targetTexture = null;
        if (feed != null)
        {
            feed.Release();
            Destroy(feed);
        }
        if (panel != null) Destroy(panel);
    }
}
