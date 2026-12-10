using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

internal sealed class SessionListQuery
{
    internal enum SortField { Date, Scenario, ParticipantId, Status }

    internal static readonly StringComparer TextComparer = StringComparer.OrdinalIgnoreCase;

    internal string Scenario { get; set; }
    internal string ParticipantId { get; set; }
    internal string Status { get; set; }
    internal DateTime? FromDate { get; set; }
    internal DateTime? ToDate { get; set; }
    internal SortField OrderBy { get; set; } = SortField.Date;
    internal bool Descending { get; set; } = true;

    internal static string ScenarioName(NormalizedSessionData session) =>
        string.IsNullOrWhiteSpace(session.scenario_type) ? "Unknown scenario" : session.scenario_type.Trim();

    internal static string ParticipantKey(NormalizedSessionData session) => session.user_id?.Trim() ?? "";

    internal static string ParticipantLabel(string id)
    {
        if (string.IsNullOrEmpty(id)) return "Unknown ID";
        return id.Length >= 6 ? "P_" + id.Substring(0, 6) : id;
    }

    // Older records have no status and are shown as completed in the existing dashboards.
    internal static string StatusName(NormalizedSessionData session)
    {
        string status = session.status?.Trim();
        if (string.IsNullOrEmpty(status) || TextComparer.Equals(status, "Completed")) return "Completed";
        return TextComparer.Equals(status, "Incomplete") ? "Incomplete" : status;
    }

    internal static DateTime? SessionTime(NormalizedSessionData session)
    {
        return DateTime.TryParse(session.start_time, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var time)
            ? time
            : (DateTime?)null;
    }

    internal List<NormalizedSessionData> Apply(IEnumerable<NormalizedSessionData> sessions, string search = null)
    {
        string query = search?.Trim() ?? "";
        var records = sessions.Where(session => session != null)
            .Select(session => new { Session = session, Time = SessionTime(session) })
            .Where(record => Matches(record.Session, record.Time?.Date, query));

        var newestFirst = records.OrderByDescending(record => record.Time);
        switch (OrderBy)
        {
            case SortField.Scenario:
                records = SortText(newestFirst, record => ScenarioName(record.Session));
                break;
            case SortField.ParticipantId:
                records = SortText(newestFirst, record => ParticipantKey(record.Session));
                break;
            case SortField.Status:
                records = SortText(newestFirst, record => StatusName(record.Session));
                break;
            default:
                records = Descending ? newestFirst : records.OrderBy(record => !record.Time.HasValue).ThenBy(record => record.Time);
                break;
        }

        return records.Select(record => record.Session).ToList();
    }

    private bool Matches(NormalizedSessionData session, DateTime? date, string query)
    {
        string scenario = ScenarioName(session);
        string participant = ParticipantKey(session);
        string status = StatusName(session);
        return (Scenario == null || TextComparer.Equals(Scenario, scenario)) &&
               (ParticipantId == null || TextComparer.Equals(ParticipantId, participant)) &&
               (Status == null || TextComparer.Equals(Status, status)) &&
               (!FromDate.HasValue || (date.HasValue && date.Value >= FromDate.Value)) &&
               (!ToDate.HasValue || (date.HasValue && date.Value <= ToDate.Value)) &&
               (query.Length == 0 || Contains(participant, query) || Contains(ParticipantLabel(participant), query) ||
                Contains(scenario, query) || Contains(session.scenario_topic, query));
    }

    private IEnumerable<T> SortText<T>(IEnumerable<T> records, Func<T, string> key) =>
        Descending ? records.OrderByDescending(key, TextComparer) : records.OrderBy(key, TextComparer);

    private static bool Contains(string text, string query) =>
        text != null && text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
}
