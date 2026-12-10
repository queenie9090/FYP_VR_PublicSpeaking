using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.SceneManagement;
using TMPro;

public class EducatorDashboardController : MonoBehaviour
{
    [Header("Dependencies")]
    [SerializeField] private SupabaseManager supabaseManager;

    [Header("Cohort Table Setup")]
    [SerializeField] private Transform cohortTableContent; // Viewport/Content RectTransform
    [SerializeField] private GameObject cohortRowPrefab;   // Prefab with EducatorCohortRowUI
    [SerializeField] private TMP_InputField searchInputField;
    [SerializeField] private SessionListFilterMenu filterMenu;

    [Header("Selected Record Inspector")]
    [SerializeField] private TMP_Text selectedRecordDetailsText; // Left side: Sensor metrics
    [SerializeField] private TMP_Text aiFeedbackText;            // Right side: AI Performance Feedback
    [SerializeField] private ScrollRect aiFeedbackScrollRect;

    [Header("Export Action Buttons")]
    [SerializeField] private Button exportPdfButton;
    [SerializeField] private Button exportCsvButton;
    [SerializeField] private Button exportJsonButton;

    [Header("Navigation")]
    [SerializeField] private Button backToMenuButton;

    private List<NormalizedSessionData> allCohortSessions = new List<NormalizedSessionData>();
    private NormalizedSessionData currentlyInspectedSession;
    private readonly SessionListQuery sessionQuery = new SessionListQuery();

    private void Start()
    {
        if (backToMenuButton != null)
        {
            backToMenuButton.onClick.AddListener(() =>
            {
                SceneManager.LoadScene("MainMenu"); // Load back to Main Menu
            });
        }

        if (searchInputField != null)
            searchInputField.onValueChanged.AddListener(OnSearchChanged);

        filterMenu?.Initialize(sessionQuery, true, RefreshCohortTable);

        if (exportPdfButton != null)
            exportPdfButton.onClick.AddListener(OnExportPdfClicked);

        if (exportCsvButton != null)
            exportCsvButton.onClick.AddListener(OnExportCsvClicked);

        if (exportJsonButton != null)
            exportJsonButton.onClick.AddListener(OnExportJsonClicked);

        UpdateExportButtons(null);
        FetchAllParticipantData();
    }

    private void OnDestroy()
    {
        if (searchInputField != null) searchInputField.onValueChanged.RemoveListener(OnSearchChanged);
    }

    private void FetchAllParticipantData()
    {
        if (supabaseManager == null)
        {
            Debug.LogError("[EducatorDashboard] SupabaseManager reference is missing!");
            return;
        }

        StartCoroutine(supabaseManager.GetAllCohortNormalizedSessions((sessions) =>
        {
            allCohortSessions = sessions ?? new List<NormalizedSessionData>();
            filterMenu?.SetSessions(allCohortSessions);
            RefreshCohortTable();
        }, (error) =>
        {
            Debug.LogError($"[EducatorDashboard] Error fetching cohort data: {error}");
            if (selectedRecordDetailsText != null)
                selectedRecordDetailsText.text = "<color=#FF8A65><b>Failed to load cohort data.</b>\nPlease check network connection.</color>";
        }));
    }

    private void PopulateCohortTable(List<NormalizedSessionData> sessions)
    {
        foreach (Transform child in cohortTableContent)
        {
            child.gameObject.SetActive(false);
            Destroy(child.gameObject);
        }

        if (sessions.Count == 0)
        {
            currentlyInspectedSession = null;
            UpdateExportButtons(null);
            if (selectedRecordDetailsText != null)
                selectedRecordDetailsText.text = allCohortSessions.Count == 0
                    ? "<b>PARTICIPANT PERFORMANCE DETAILS</b>\n\n<i>No cohort session records found.</i>"
                    : "<i>No sessions match your search and filters.</i>";

            if (aiFeedbackText != null)
                aiFeedbackText.text = "<i>No feedback available.</i>";
            return;
        }

        for (int i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            GameObject rowGO = Instantiate(cohortRowPrefab, cohortTableContent);

            EducatorCohortRowUI rowUI = rowGO.GetComponent<EducatorCohortRowUI>();
            if (rowUI != null)
            {
                rowUI.Setup(session, OnParticipantSelectedForInspection);
            }
        }

        Canvas.ForceUpdateCanvases();
        if (cohortTableContent is RectTransform contentRect)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(contentRect);
        }

        if (!sessions.Contains(currentlyInspectedSession))
            OnParticipantSelectedForInspection(sessions[0]);
    }

    private void OnSearchChanged(string _) => RefreshCohortTable();

    private void RefreshCohortTable()
    {
        PopulateCohortTable(sessionQuery.Apply(allCohortSessions, searchInputField != null ? searchInputField.text : null));
    }

    private void OnParticipantSelectedForInspection(NormalizedSessionData session)
    {
        currentlyInspectedSession = session;
        UpdateExportButtons(session);
        if (session == null) return;

        string participantShortId = SessionListQuery.ParticipantLabel(SessionListQuery.ParticipantKey(session));
        var parsed = SessionListQuery.SessionTime(session);

        var metric = (session.performance_metric != null && session.performance_metric.Count > 0)
            ? session.performance_metric[0]
            : null;

        if (metric == null)
        {
            if (selectedRecordDetailsText != null)
                selectedRecordDetailsText.text = "<b>Performance metrics are not available for this session.</b> You can still export its JSON record.";
            if (aiFeedbackText != null) aiFeedbackText.text = "<i>No feedback available.</i>";
            return;
        }

        float eyeContact = metric.eye_contact_pct;
        float wpm = metric != null ? metric.average_wpm : 0f;
        int fillers = metric != null ? metric.filler_word_count : 0;
        string paceEvaluation = wpm < 110 ? "Slow" : (wpm <= 160 ? "Optimal Pace" : "Fast");

        // 1. Render Left Panel: Sensor Details
        if (selectedRecordDetailsText != null)
        {
            selectedRecordDetailsText.text =
                $"<b>• Visual Engagement:</b> {eyeContact:F1}% Eye Contact with AI Avatar\n" +
                $"<b>• Speaking Rate:</b> {wpm:F0} WPM ({paceEvaluation})\n" +
                $"<b>• Communication Hesitancies:</b> {fillers} Filler Words Used (\"um\", \"like\")\n" +
                $"<b>• Associated Log Record:</b> Log_{participantShortId}_{parsed:yyyyMMdd}.json";
        }

        // 2. Render Right Panel: AI Feedback Summary
        if (aiFeedbackText != null)
        {
            string summary = (metric != null && !string.IsNullOrEmpty(metric.ai_feedback_summary))
                ? metric.ai_feedback_summary
                : "No qualitative AI feedback summary recorded for this session.";

            aiFeedbackText.text =
                $"<i>\"{summary}\"</i>";
        }

        Canvas.ForceUpdateCanvases();
        if (aiFeedbackText != null && aiFeedbackText.transform.parent is RectTransform feedbackContentRect)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(feedbackContentRect);
        }
        if (aiFeedbackScrollRect != null)
        {
            aiFeedbackScrollRect.verticalNormalizedPosition = 1f;
        }
    }

    private void UpdateExportButtons(NormalizedSessionData session)
    {
        bool hasSession = session != null;
        bool hasMetrics = hasSession && session.performance_metric != null &&
            session.performance_metric.Count > 0 && session.performance_metric[0] != null;
        if (exportPdfButton != null) exportPdfButton.interactable = hasMetrics;
        if (exportCsvButton != null) exportCsvButton.interactable = hasMetrics;
        if (exportJsonButton != null) exportJsonButton.interactable = hasSession;
    }

    private void ShowExportError(string message)
    {
        if (selectedRecordDetailsText != null)
            selectedRecordDetailsText.text += "\n\n<color=#FF8A65>" + message + "</color>";
    }

    private void OnExportPdfClicked()
    {
        if (currentlyInspectedSession != null)
        {
            DataExporter.ExportWithFeedback(() => DataExporter.ExportToPDFReport(currentlyInspectedSession), ShowExportError);
        }
    }

    private void OnExportCsvClicked()
    {
        if (currentlyInspectedSession != null)
        {
            DataExporter.ExportWithFeedback(() => DataExporter.ExportToCSV(currentlyInspectedSession), ShowExportError);
        }
    }

    private void OnExportJsonClicked()
    {
        if (currentlyInspectedSession != null)
        {
            DataExporter.ExportWithFeedback(() => DataExporter.ExportToJSON(currentlyInspectedSession), ShowExportError);
        }
    }
}