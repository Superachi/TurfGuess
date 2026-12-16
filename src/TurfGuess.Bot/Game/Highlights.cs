using System.Globalization;
using TurfGuess.Core.Util;

namespace TurfGuess.Bot.Game;

/// <summary>The weekly awards besides winning on points. The order here is the order they are listed in.</summary>
public enum Award
{
    Speedster,
    Thinker,
    CalculatedGambler,
    Strategist,
    Analyst,
    RiskTaker,
    Sniper,
    Expressive,
}

/// <summary>An award that goes into the week summary, with the one or two players who share it.</summary>
public sealed record Highlight(Award Award, IReadOnlyList<ulong> UserIds);

/// <summary>One player's vote in a revealed round. <see cref="SecondsToVote"/> is null when the first vote wasn't recorded.</summary>
public sealed record WeekVote(ulong UserId, long RoundId, DateTimeOffset RevealAt, bool Correct, bool Bet, int Delta, long? SecondsToVote);

/// <summary>What a player did besides voting in a week's rounds.</summary>
public sealed record WeekActivity(ulong UserId, int Changes, int InfoRounds);

/// <summary>The bot's messages about one revealed ranked round.</summary>
public sealed record RoundMessages(ulong ChannelId, DateTimeOffset RevealAt, ulong? MessageId, ulong RevealMessageId, IReadOnlyList<ulong> ReminderIds);

/// <summary>A message the bot posted.</summary>
public sealed record BotMessage(ulong ChannelId, ulong MessageId);

/// <summary>Pure rules for the weekly highlights (docs/WEEKLY_COMPETITION.md). No database, no Discord.</summary>
public static class Highlights
{
    public const int MaxShown = 3;

    /// <summary>An award shared by more players than this isn't special enough to be drawn.</summary>
    private const int MaxShared = 2;

    private const int MinDaysForGambler = 4;

    /// <summary>
    /// Every award that has a winner this week. Only players who voted can win one.
    /// <paramref name="votes"/> must be in the order the rounds were revealed.
    /// </summary>
    public static IReadOnlyList<Highlight> Eligible(IReadOnlyList<WeekVote> votes, IReadOnlyList<WeekActivity> activities,
        IReadOnlyDictionary<ulong, int> reactions, TimeZoneInfo zone)
    {
        var players = votes.GroupBy(v => v.UserId).ToDictionary(g => g.Key, g => g.ToList());
        int Days(List<WeekVote> own) => own.Select(v => Weekly.DayOfWeek(v.RevealAt, zone)).Distinct().Count();

        var found = new List<Highlight>();
        void Add(Award award, IEnumerable<(ulong UserId, double Value)> values, bool lowest = false, int maxShared = MaxShared)
        {
            var list = values.ToList();
            if (list.Count == 0) return;
            double best = lowest ? list.Min(x => x.Value) : list.Max(x => x.Value);
            var winners = list.Where(x => x.Value == best).Select(x => x.UserId).Order().ToList();
            if (winners.Count <= maxShared) found.Add(new Highlight(award, winners));
        }

        // Speed: only players who voted on all 7 days, with every one of their votes timed. Being fastest
        // of one says nothing, so it takes at least two of them.
        var timed = players
            .Where(p => Days(p.Value) == 7 && p.Value.All(v => v.SecondsToVote is not null))
            .Select(p => (p.Key, p.Value.Average(v => (double)v.SecondsToVote!.Value)))
            .ToList();
        if (timed.Count >= 2)
        {
            Add(Award.Speedster, timed, lowest: true);
            Add(Award.Thinker, timed);
        }

        Add(Award.CalculatedGambler,
            players.Where(p => Days(p.Value) >= MinDaysForGambler).Select(p => (p.Key, (double)p.Value.Count(v => v.Bet))),
            lowest: true, maxShared: 1);

        var byVoters = activities.Where(a => players.ContainsKey(a.UserId)).ToList();
        Add(Award.Strategist, byVoters.Where(a => a.InfoRounds > 0).Select(a => (a.UserId, (double)a.InfoRounds)));
        Add(Award.Analyst, byVoters.Where(a => a.Changes > 0).Select(a => (a.UserId, (double)a.Changes)));

        Add(Award.RiskTaker, players
            .Select(p => (p.Key, (double)p.Value.Where(v => v.Bet && !v.Correct).Sum(v => -v.Delta)))
            .Where(x => x.Item2 > 0));

        // The win streak a player ends the week with, counting only this week's rounds. Skipped rounds don't break it.
        Add(Award.Sniper, players
            .Select(p => (p.Key, (double)Enumerable.Reverse(p.Value).TakeWhile(v => v.Correct).Count()))
            .Where(x => x.Item2 >= MessageText.MinStreakShown));

        Add(Award.Expressive, reactions.Where(r => r.Value > 0 && players.ContainsKey(r.Key)).Select(r => (r.Key, (double)r.Value)));

        return found;
    }

    /// <summary>
    /// Draws at most <see cref="MaxShown"/> of the eligible awards. The draw follows from the week, so a
    /// retried summary shows the same ones while the data is unchanged.
    /// </summary>
    public static IReadOnlyList<Highlight> Pick(IReadOnlyList<Highlight> eligible, string weekStart)
    {
        var pool = eligible.ToList();
        var rng = new Rng(ulong.Parse(weekStart.Replace("-", ""), CultureInfo.InvariantCulture));
        var picked = new List<Highlight>();
        while (picked.Count < MaxShown && pool.Count > 0)
        {
            int i = rng.Next(0, pool.Count);
            picked.Add(pool[i]);
            pool.RemoveAt(i);
        }
        return picked.OrderBy(h => h.Award).ToList();
    }

    /// <summary>
    /// The messages whose reactions count for a week: the round posts, reminders and reveals of its rounds,
    /// except the last reveal. That one is posted seconds before the summary, so it counts for the next week.
    /// <paramref name="rounds"/> must be in the order they were revealed.
    /// </summary>
    public static IReadOnlyList<BotMessage> ReactionMessages(IReadOnlyList<RoundMessages> rounds, string weekStart, TimeZoneInfo zone)
    {
        var week = rounds.Where(r => Weekly.WeekStart(r.RevealAt, zone) == weekStart).ToList();
        var before = rounds.LastOrDefault(r => string.CompareOrdinal(Weekly.WeekStart(r.RevealAt, zone), weekStart) < 0);

        var messages = new List<BotMessage>();
        if (before is not null) messages.Add(new BotMessage(before.ChannelId, before.RevealMessageId));
        for (int i = 0; i < week.Count; i++)
        {
            var r = week[i];
            if (r.MessageId is { } id) messages.Add(new BotMessage(r.ChannelId, id));
            messages.AddRange(r.ReminderIds.Select(reminder => new BotMessage(r.ChannelId, reminder)));
            if (i < week.Count - 1) messages.Add(new BotMessage(r.ChannelId, r.RevealMessageId));
        }
        return messages;
    }
}
