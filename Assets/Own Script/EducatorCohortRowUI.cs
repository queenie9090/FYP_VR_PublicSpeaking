using UnityEngine;
using UnityEngine.UI;
using TMPro;

public class EducatorCohortRowUI : MonoBehaviour
{
    [SerializeField] private TMP_Text rowText;
    [SerializeField] private Button selectRowButton;

    private NormalizedSessionData boundSessionData;
    private System.Action<NormalizedSessionData> onSelectCallback;

    public void Setup(NormalizedSessionData data, System.Action<NormalizedSessionData> onSelect)
    {
        boundSessionData = data;
        onSelectCallback = onSelect;

        string shortId = SessionListQuery.ParticipantLabel(SessionListQuery.ParticipantKey(data));
        string cleanDate = SessionListQuery.SessionTime(data)?.ToString("yyyy-MM-dd") ?? data.start_time;

        string durationStr = $"{data.duration_seconds / 60:F0}m {data.duration_seconds % 60:F0}s";

        float overallScore = (data.performance_metric != null && data.performance_metric.Count > 0)
            ? data.performance_metric[0]?.overall_score ?? 0f
            : 0f;

        string status = SessionListQuery.StatusName(data);
        string statusTag = status == "Completed" ? $"<color=#81C784>{status}</color>" : $"<color=#FF8A65>{status}</color>";

        // Format single line with <pos> tags
        if (rowText != null)
        {
            rowText.text = $"<pos=3%>{shortId}" +
                           $"<pos=23%>{cleanDate}" +
                           $"<pos=42%>{SessionListQuery.ScenarioName(data)}" +
                           $"<pos=58%>{durationStr}" +
                           $"<pos=73%>{overallScore:F0}%" +
                           $"<pos=85%>{statusTag}";
        }
        else
        {
            Debug.LogError("[EducatorCohortRowUI] rowText reference is missing on prefab!");
        }

        // Bind button click listener
        if (selectRowButton != null)
        {
            selectRowButton.onClick.RemoveAllListeners();
            selectRowButton.onClick.AddListener(() => onSelectCallback?.Invoke(boundSessionData));
        }
        else
        {
            Debug.LogError("[EducatorCohortRowUI] selectRowButton reference is missing on prefab!");
        }
    }
}
