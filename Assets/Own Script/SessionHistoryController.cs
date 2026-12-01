using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using UnityEngine.SceneManagement;

public class SessionHistoryController : MonoBehaviour
{
    [Header("Dependencies")]
    [SerializeField] private SupabaseManager supabaseManager;

    [Header("Left Panel: Scroll View Container")]
    [SerializeField] private Transform scrollContentTransform; // Content RectTransform of ScrollView
    [SerializeField] private GameObject sessionHistoryCardPrefab; // SessionHistoryCard Prefab

    [SerializeField] private SessionListFilterMenu filterMenu;

    [Header("Loading Indicator")]
    [SerializeField] private GameObject loadingIndicator; // Spinner or Loading Text Panel

    [Header("Right Panel: Combined Session Details")]
    [SerializeField] private TMP_Text selectedSessionDetailsText; // Single combined text field for details

    [Header("Action Buttons")]
    [SerializeField] private Button viewDetailedAnalyticsButton;
    [SerializeField] private Button exportPdfReportButton;

    private NormalizedSessionData selectedSessionData;
    private List<NormalizedSessionData> allSessions = new List<NormalizedSessionData>();
    private readonly SessionListQuery sessionQuery = new SessionListQuery();
    private int fetchRevision;

    private void Awake() => filterMenu?.Initialize(sessionQuery, false, RefreshHistoryList);

    private void OnEnable() => FetchUserSessionHistory();

    private void OnDisable()
    {
        fetchRevision++;
        filterMenu?.Close();
    }

    private void Start()
    {
        if (viewDetailedAnalyticsButton != null)
            viewDetailedAnalyticsButton.onClick.AddListener(OnViewDetailedAnalyticsClicked);

        if (exportPdfReportButton != null)
            exportPdfReportButton.onClick.AddListener(OnExportPdfClicked);
    }

    private void FetchUserSessionHistory()
    {
        string userId = UserSession.IsLoggedIn ? UserSession.CurrentUserId : "UNAUTHENTICATED_USER";

        if (supabaseManager == null)
        {
            Debug.LogError("[SessionHistory] SupabaseManager reference missing!");
            return;
        }

        // 1. Show loading indicator and reset right panel text
        if (loadingIndicator != null)
            loadingIndicator.SetActive(true);

        if (selectedSessionDetailsText != null)
            selectedSessionDetailsText.text = "<color=#94A3B8><i>Loading session details...</i></color>";

        selectedSessionData = null;
        allSessions.Clear();
        filterMenu?.SetSessions(allSessions);
        ClearCards();

        int revision = ++fetchRevision;
        StartCoroutine(supabaseManager.GetAllUserNormalizedSessions(userId, (sessions) =>
        {
            if (revision != fetchRevision) return;
            // Hide loading indicator upon success
            if (loadingIndicator != null)
                loadingIndicator.SetActive(false);

            allSessions = sessions ?? new List<NormalizedSessionData>();
            filterMenu?.SetSessions(allSessions);
            RefreshHistoryList();
        }, (error) =>
        {
            if (revision != fetchRevision) return;
            // Hide loading indicator on error and inform user
            if (loadingIndicator != null)
                loadingIndicator.SetActive(false);

            Debug.LogError($"[SessionHistory] Error fetching session list: {error}");

            if (selectedSessionDetailsText != null)
                selectedSessionDetailsText.text = "<color=#FF8A65><b>Failed to load session history.</b>\nPlease check your internet connection.</color>";
        }));
    }

    private void RefreshHistoryList() => PopulateHistoryList(sessionQuery.Apply(allSessions));

    private void ClearCards()
    {
        foreach (Transform child in scrollContentTransform)
        {
            child.gameObject.SetActive(false);
            Destroy(child.gameObject);
        }
    }

    private void PopulateHistoryList(List<NormalizedSessionData> sessions)
    {
        ClearCards();
        if (sessions.Count == 0)
        {
            ClearSelectedDetails();
            return;
        }

        // Instantiate card items for each session
        for (int i = 0; i < sessions.Count; i++)
        {
            var data = sessions[i];
            GameObject cardGO = Instantiate(sessionHistoryCardPrefab, scrollContentTransform);

            SessionHistoryItemUI itemUI = cardGO.GetComponent<SessionHistoryItemUI>();
            if (itemUI != null)
            {
                itemUI.Setup(i + 1, data, OnSessionCardSelected);
            }
        }

        // Force scroll view layout recalculation
        Canvas.ForceUpdateCanvases();
        LayoutRebuilder.ForceRebuildLayoutImmediate(scrollContentTransform as RectTransform);

        if (!sessions.Contains(selectedSessionData))
            OnSessionCardSelected(sessions[0]);
    }

    private void OnSessionCardSelected(NormalizedSessionData data)
    {
        selectedSessionData = data;

        if (selectedSessionDetailsText != null)
        {
            string shortSessionId = !string.IsNullOrEmpty(data.session_id) && data.session_id.Length >= 8
                ? data.session_id.Substring(0, 8) + "..."
                : data.session_id;

            string formattedDateTime = SessionListQuery.SessionTime(data)?.ToString("MMM dd, yyyy HH:mm") ?? data.start_time;
            string status = SessionListQuery.StatusName(data);

            selectedSessionDetailsText.text =
                $"<color=#94A3B8>Session ID :</color> <color=#FFFFFF><b>{shortSessionId}</b></color>\n" +
                $"<color=#94A3B8>Date & Time :</color> <color=#FFFFFF><b>{formattedDateTime}</b></color>\n" +
                $"<color=#94A3B8>Topic / Activity :</color> <color=#4FC3F7><b>{data.scenario_topic}</b></color>\n" +
                $"<color=#94A3B8>Difficulty Level :</color> <color=#FFFFFF><b>{data.difficulty_level}</b></color>\n" +
                $"<color=#94A3B8>Session Length :</color> <color=#81C784><b>{data.duration_seconds:F0} seconds</b></color>\n" +
                $"<color=#94A3B8>Status :</color> <b>{status}</b>";
        }
    }

    private void ClearSelectedDetails()
    {
        selectedSessionData = null;
        if (selectedSessionDetailsText != null)
        {
            selectedSessionDetailsText.text =
                "<b>SELECTED SESSION DETAILS</b>\n\n" +
                (allSessions.Count == 0 ? "<i>No historical session records found.</i>" : "<i>No sessions match your filters.</i>");
        }
    }

    private void OnViewDetailedAnalyticsClicked()
    {
        if (selectedSessionData != null)
        {
            UserSession.CurrentSessionData = selectedSessionData;
            SceneManager.LoadScene("DashboardScene");
        }
    }

    private void ShowExportError(string message)
    {
        if (selectedSessionDetailsText != null) selectedSessionDetailsText.text += "\n\n<color=#FF8A65>" + message + "</color>";
    }

    private void OnExportPdfClicked()
    {
        if (selectedSessionData != null)
        {
            if (selectedSessionData.performance_metric == null || selectedSessionData.performance_metric.Count == 0 || selectedSessionData.performance_metric[0] == null)
            {
                ShowExportError("This session has no performance metrics to export. You can still view its details.");
                return;
            }
            DataExporter.ExportWithFeedback(() => DataExporter.ExportToPDFReport(selectedSessionData), ShowExportError);
        }
    }
}