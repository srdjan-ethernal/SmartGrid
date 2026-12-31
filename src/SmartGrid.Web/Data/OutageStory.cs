using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>What happened in an outage, in sentences: for the management, the newspaper and the customer who asks. Written only from what is recorded.</summary>
public static class OutageStory
{
    /// <summary>As long as the note of an outage may be.</summary>
    public const int MaxLength = 1000;

    public static string Write(OutageRow outage, IReadOnlyList<OrderRow> orders, DateTime now)
    {
        List<string> text = [];
        var day = ShowShortTime(outage.StartedAt);
        var place = outage.Section is { Length: > 0 } section ? L($"na deonici {section}") : outage.Device == "" ? "" : L($"kod {outage.Device}");
        text.Add(outage.Origin switch
        {
            OutageOrigin.Trip => L($"Zaštita je {day} isključila {(outage.Device == "" ? outage.Feeder : outage.Device)} zbog kvara {place}.").Replace(" .", "."),
            _ when outage.PlannedOrderId is not null => L($"Od {day} napajanje je isključeno zbog planiranih radova {place}.").Replace(" .", "."),
            _ => L($"Prekid je počeo {day} {place}.").Replace(" .", "."),
        });
        if (outage.Cause is not (OutageCause.Unknown or OutageCause.Planned)) text.Add(L($"Uzrok: {outage.Cause.Text().ToLowerInvariant()}."));
        var stations = outage.Stations.Select(s => s.Station).Distinct().Count();
        text.Add(L($"Bez napona je ostalo {outage.Customers:N0} potrošača (stanica: {stations})."));

        // Who got the supply back, and when, in at most three steps.
        var back = outage.Stations.Where(s => s.To is not null).GroupBy(s => new DateTime(s.To!.Value.Year, s.To.Value.Month, s.To.Value.Day, s.To.Value.Hour, s.To.Value.Minute, 0)).OrderBy(g => g.Key).ToList();
        if (back.Count > 0)
        {
            var (first, last) = (back[0], back[^1]);
            var length = OutageLength(first.Max(s => s.To!.Value) - outage.StartedAt);
            if (back.Count == 1 && outage.CustomersOut == 0) text.Add(L($"Svi su ponovo dobili napon u {first.Key:HH:mm}, posle {length}."));
            else
            {
                text.Add(L($"Za {first.Sum(s => s.Customers):N0} potrošača napon je vraćen posle {length}."));
                if (outage.CustomersOut == 0) text.Add(L($"Poslednji su dobili napon u {last.Key:HH:mm}, posle {OutageLength(last.Max(s => s.To!.Value) - outage.StartedAt)}."));
            }
        }
        if (outage.CustomersOut > 0) text.Add(L($"Trenutno je bez napona {outage.CustomersOut:N0} potrošača."));

        var order = orders.Where(o => o.Status != OrderStatus.Cancelled).OrderByDescending(o => o.Status == OrderStatus.Done).ThenBy(o => o.Id).FirstOrDefault();
        if (order is { Status: OrderStatus.Done, StartedAt: { } from, FinishedAt: { } to } && to > from)
            text.Add(L($"{order.Crew?.Name ?? L("Ekipa")} je radila {OutageLength(to - from)}: {OutageDesk.Clip(order.Result.Trim().TrimEnd('.'), 300)}."));
        else if (order is not null && outage.EndedAt is null)
            text.Add(order.Crew is null ? L($"Nalog {order.Id} čeka ekipu.") : L($"Na kvaru je {order.Crew.Name} ({order.Status.Text().ToLowerInvariant()})."));
        if (outage is { EndedAt: null, EstimatedAt: { } at } && at > now) text.Add(L($"Povratak napajanja se očekuje oko {at:HH:mm}."));
        return OutageDesk.Clip(string.Join(" ", text), MaxLength);
    }

    internal static string OutageLength(TimeSpan t) => t.TotalMinutes < 60 ? $"{Math.Max(1, t.TotalMinutes):0} min" : $"{(int)t.TotalHours} h {t.Minutes:00} min";
}
