using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using SortField = SessionListQuery.SortField;

public sealed class SessionListFilterMenu : MonoBehaviour
{
    [SerializeField] private Button openButton;
    [SerializeField] private GameObject panel;
    [SerializeField] private Button resetButton;
    [SerializeField] private Button doneButton;
    [SerializeField] private TMP_Dropdown scenario;
    [SerializeField] private TMP_Dropdown participant;
    [SerializeField] private TMP_Dropdown status;
    [SerializeField] private TMP_Dropdown from;
    [SerializeField] private TMP_Dropdown to;
    [SerializeField] private TMP_Dropdown sortBy;

    private SessionListQuery query;
    private Action onChanged;
    private bool includeParticipant;

    private List<string> scenarios = new List<string>();
    private List<string> participants = new List<string>();
    private List<string> statuses = new List<string>();
    private List<DateTime> dates = new List<DateTime>();

    internal void Initialize(SessionListQuery query, bool includeParticipant, Action onChanged)
    {
        this.query = query;
        this.onChanged = onChanged;
        this.includeParticipant = includeParticipant;

        openButton.onClick.AddListener(Toggle);
        resetButton.onClick.AddListener(ResetFilters);
        doneButton.onClick.AddListener(Close);

        Bind(scenario, index => query.Scenario = index == 0 ? null : scenarios[index - 1]);
        if (includeParticipant)
            Bind(participant, index => query.ParticipantId = index == 0 ? null : participants[index - 1]);
        Bind(status, index => query.Status = index == 0 ? null : statuses[index - 1]);
        Bind(from, index => query.FromDate = index == 0 ? null : (DateTime?)dates[index - 1]);
        Bind(to, index => query.ToDate = index == 0 ? null : (DateTime?)dates[index - 1]);

        var sortOptions = new List<(string Label, SortField Field, bool Descending)>
        {
            ("Date · Newest first", SortField.Date, true),
            ("Date · Oldest first", SortField.Date, false),
            ("Scenario · A to Z", SortField.Scenario, false),
            ("Scenario · Z to A", SortField.Scenario, true),
            ("Status · A to Z", SortField.Status, false),
            ("Status · Z to A", SortField.Status, true)
        };
        if (includeParticipant)
        {
            sortOptions.Add(("Participant ID · A to Z", SortField.ParticipantId, false));
            sortOptions.Add(("Participant ID · Z to A", SortField.ParticipantId, true));
        }

        sortBy.ClearOptions();
        sortBy.AddOptions(sortOptions.Select(option => option.Label).ToList());
        Bind(sortBy, index =>
        {
            var option = sortOptions[index];
            query.OrderBy = option.Field;
            query.Descending = option.Descending;
        });

        SetSessions(Array.Empty<NormalizedSessionData>());
        Close();
    }

    private void Bind(TMP_Dropdown dropdown, Action<int> onSelected)
    {
        dropdown.onValueChanged.AddListener(index =>
        {
            onSelected(index);
            onChanged();
        });
    }

    internal void SetSessions(IEnumerable<NormalizedSessionData> sessions)
    {
        var records = sessions.Where(session => session != null).ToList();
        scenarios = Distinct(records.Select(SessionListQuery.ScenarioName));
        participants = Distinct(records.Select(SessionListQuery.ParticipantKey));
        statuses = Distinct(records.Select(SessionListQuery.StatusName));
        dates = records.Select(SessionListQuery.SessionTime).Where(time => time.HasValue)
            .Select(time => time.Value.Date).Distinct().OrderByDescending(date => date).ToList();

        if (query.Scenario != null && !scenarios.Contains(query.Scenario, SessionListQuery.TextComparer)) query.Scenario = null;
        if (query.ParticipantId != null && !participants.Contains(query.ParticipantId, SessionListQuery.TextComparer)) query.ParticipantId = null;
        if (query.Status != null && !statuses.Contains(query.Status, SessionListQuery.TextComparer)) query.Status = null;
        if (query.FromDate.HasValue && !dates.Contains(query.FromDate.Value)) query.FromDate = null;
        if (query.ToDate.HasValue && !dates.Contains(query.ToDate.Value)) query.ToDate = null;

        SetOptions(scenario, "All scenarios", scenarios, FindOption(scenarios, query.Scenario));
        SetOptions(status, "All statuses", statuses, FindOption(statuses, query.Status));
        if (includeParticipant)
        {
            var duplicateLabels = participants.GroupBy(SessionListQuery.ParticipantLabel, SessionListQuery.TextComparer)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(SessionListQuery.TextComparer);
            var labels = participants.Select(id =>
            {
                string label = SessionListQuery.ParticipantLabel(id);
                return duplicateLabels.Contains(label) && id.Length >= 6 ? label + "..." + id.Substring(id.Length - 4) : label;
            });
            SetOptions(participant, "All participants", labels, FindOption(participants, query.ParticipantId));
        }
        var dateLabels = dates.Select(date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        SetOptions(from, "Any start date", dateLabels, query.FromDate.HasValue ? dates.IndexOf(query.FromDate.Value) + 1 : 0);
        SetOptions(to, "Any end date", dateLabels, query.ToDate.HasValue ? dates.IndexOf(query.ToDate.Value) + 1 : 0);
        openButton.interactable = records.Count > 0;
    }

    internal void Close()
    {
        if (panel != null) panel.SetActive(false);
    }

    private void Toggle()
    {
        panel.SetActive(!panel.activeSelf);
    }

    private void ResetFilters()
    {
        query.Scenario = query.ParticipantId = query.Status = null;
        query.FromDate = query.ToDate = null;
        query.OrderBy = SortField.Date;
        query.Descending = true;
        foreach (var dropdown in new[] { scenario, participant, status, from, to, sortBy })
        {
            if (dropdown != null) dropdown.SetValueWithoutNotify(0);
        }
        onChanged();
    }

    private static List<string> Distinct(IEnumerable<string> values) =>
        values.Distinct(SessionListQuery.TextComparer).OrderBy(value => value, SessionListQuery.TextComparer).ToList();

    private static int FindOption(List<string> values, string selected) =>
        values.FindIndex(value => SessionListQuery.TextComparer.Equals(value, selected)) + 1;

    private static void SetOptions(TMP_Dropdown dropdown, string first, IEnumerable<string> options, int selection)
    {
        var labels = new List<string> { first };
        labels.AddRange(options);
        dropdown.ClearOptions();
        dropdown.AddOptions(labels);
        dropdown.SetValueWithoutNotify(selection);
        dropdown.interactable = labels.Count > 1;
    }

}
