using Dapper;
using TurfGuess.Bot.Game;

namespace TurfGuess.Bot.Data;

/// <summary>One row of <c>round_results</c>.</summary>
public sealed class ResultRecord
{
    public long RoundId { get; set; }
    public long UserId { get; set; }
    public string WeekStart { get; set; } = "";
    public long Correct { get; set; }
    public long Bet { get; set; }
    public long Delta { get; set; }
}

/// <summary>A voter at the moment of the reveal, as input for scoring.</summary>
public sealed record ScoringVote(long UserId, bool Correct, bool Bet);

/// <summary>All SQL for weekly points, wins and trophies.</summary>
public sealed class ScoreRepository(Database db)
{
    public IReadOnlyList<ResultRecord> GetResults(long roundId)
    {
        using var c = db.Open();
        return c.Query<ResultRecord>(
            "SELECT round_id, user_id, week_start, correct, bet, delta FROM round_results WHERE round_id = @roundId ORDER BY rowid",
            new { roundId }).AsList();
    }

    /// <summary>
    /// Scores a revealed round, once. The weekly score never drops below 0, so each result is applied
    /// in order on top of the player's score so far this week. Calling it again for the same round
    /// changes nothing and returns the stored results (a crash between scoring and the reveal is safe).
    /// </summary>
    public IReadOnlyList<ResultRecord> ScoreRound(long roundId, string weekStart, int points, IReadOnlyList<ScoringVote> votes)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();

        bool done = c.ExecuteScalar<long>("SELECT COUNT(*) FROM round_results WHERE round_id = @roundId", new { roundId }, tx) > 0;
        if (!done)
        {
            foreach (var v in votes)
            {
                long current = c.ExecuteScalar<long>(
                    "SELECT COALESCE(SUM(delta), 0) FROM round_results WHERE week_start = @weekStart AND user_id = @UserId",
                    new { weekStart, v.UserId }, tx);
                int delta = Weekly.AppliedDelta((int)current, Weekly.RawDelta(points, v.Correct, v.Bet));
                c.Execute("""
                    INSERT INTO round_results (round_id, user_id, week_start, correct, bet, delta)
                    VALUES (@roundId, @UserId, @weekStart, @correct, @bet, @delta)
                    """, new { roundId, v.UserId, weekStart, correct = v.Correct ? 1 : 0, bet = v.Bet ? 1 : 0, delta }, tx);
            }
        }

        tx.Commit();
        return GetResults(roundId);
    }

    /// <summary>A player's points so far in the given week (0 when they have none).</summary>
    public int WeekPoints(string weekStart, long userId)
    {
        using var c = db.Open();
        return (int)c.ExecuteScalar<long>(
            "SELECT COALESCE(SUM(delta), 0) FROM round_results WHERE week_start = @weekStart AND user_id = @userId",
            new { weekStart, userId });
    }

    /// <summary>The week's standings, best first: points, then wins (correct guesses), then id for a stable order.</summary>
    public IReadOnlyList<StandingEntry> Standings(string weekStart)
    {
        using var c = db.Open();
        return c.Query<(long UserId, long Points, long Wins)>("""
            SELECT user_id AS UserId, SUM(delta) AS Points, SUM(correct) AS Wins
            FROM round_results WHERE week_start = @weekStart
            GROUP BY user_id
            ORDER BY Points DESC, Wins DESC, user_id
            """, new { weekStart }).Select(r => new StandingEntry((ulong)r.UserId, (int)r.Points, (int)r.Wins)).ToList();
    }

    /// <summary>
    /// Everyone who ever voted in a revealed round, best first: trophies, then ranked wins, then regular wins.
    /// Wins and losses come straight from the votes, so they cover rounds from before this was shown and
    /// survive a wipe of the weekly scores. Cancelled rounds (no reveal message) are left out.
    /// </summary>
    public IReadOnlyList<AllTimeEntry> AllTime()
    {
        using var c = db.Open();
        var entries = c.Query<(long UserId, long Trophies, long RankedWins, long RankedLosses, long RegularWins, long RegularLosses)>("""
            SELECT v.user_id AS UserId,
                   (SELECT COUNT(*) FROM weekly_winners w WHERE w.user_id = v.user_id) AS Trophies,
                   COALESCE(SUM(r.kind = 'Ranked'  AND v.choice =  r.winner), 0) AS RankedWins,
                   COALESCE(SUM(r.kind = 'Ranked'  AND v.choice <> r.winner), 0) AS RankedLosses,
                   COALESCE(SUM(r.kind = 'Regular' AND v.choice =  r.winner), 0) AS RegularWins,
                   COALESCE(SUM(r.kind = 'Regular' AND v.choice <> r.winner), 0) AS RegularLosses
            FROM votes v
            JOIN rounds r ON r.id = v.round_id
            WHERE r.status = 'Done' AND r.reveal_message_id IS NOT NULL
            GROUP BY v.user_id
            ORDER BY Trophies DESC, RankedWins DESC, RegularWins DESC, v.user_id
            """).Select(x => new AllTimeEntry((ulong)x.UserId, (int)x.Trophies, (int)x.RankedWins, (int)x.RankedLosses,
                (int)x.RegularWins, (int)x.RegularLosses)).ToList();

        var ids = entries.Select(e => e.UserId).ToList();
        var ranked = Streaks(RoundKind.Ranked, ids);
        var regular = Streaks(RoundKind.Regular, ids);
        return entries.Select(e => e with
        {
            RankedStreak = ranked.GetValueOrDefault(e.UserId),
            RegularStreak = regular.GetValueOrDefault(e.UserId),
        }).ToList();
    }

    /// <summary>
    /// The current streak of each of the given players in ranked or regular rounds: how many of their most
    /// recent votes in a row were correct (positive) or wrong (negative). Rounds they skipped neither add to
    /// nor break it, and players who never voted are left out. Worked out from the votes, so it covers every revealed round and never
    /// drifts. A round that is being revealed right now isn't marked done yet, so pass its id as
    /// <paramref name="includeRoundId"/> to count it.
    /// </summary>
    public IReadOnlyDictionary<ulong, int> Streaks(RoundKind kind, IEnumerable<ulong> userIds, long? includeRoundId = null)
    {
        var ids = userIds.Select(id => (long)id).Distinct().ToList();
        var streaks = new Dictionary<ulong, int>();
        if (ids.Count == 0) return streaks;

        using var c = db.Open();
        // Newest round first; each player's streak is the run of guesses with the same outcome as their latest.
        var rows = c.Query<(long UserId, long Correct)>("""
            SELECT v.user_id AS UserId, (v.choice = r.winner) AS Correct
            FROM votes v
            JOIN rounds r ON r.id = v.round_id
            WHERE r.kind = @kind AND v.user_id IN @ids
              AND ((r.status = 'Done' AND r.reveal_message_id IS NOT NULL) OR r.id = @includeRoundId)
            ORDER BY r.reveal_at DESC, r.id DESC
            """, new { kind = kind.ToString(), ids, includeRoundId });

        var ended = new HashSet<long>();
        foreach (var (userId, correct) in rows)
        {
            if (ended.Contains(userId)) continue;
            int step = correct != 0 ? 1 : -1;
            int run = streaks.GetValueOrDefault((ulong)userId);
            if (run * step < 0) { ended.Add(userId); continue; }
            streaks[(ulong)userId] = run + step;
        }
        return streaks;
    }

    /// <summary>The standings with each player's current ranked streak filled in (see <see cref="Streaks"/>).</summary>
    public IReadOnlyList<StandingEntry> WithStreaks(IReadOnlyList<StandingEntry> standings, long? includeRoundId = null)
    {
        var streaks = Streaks(RoundKind.Ranked, standings.Select(s => s.UserId), includeRoundId);
        return standings.Select(s => s with { Streak = streaks.GetValueOrDefault(s.UserId) }).ToList();
    }

    /// <summary>The latest user name each of the given players voted under (players without one are left out).</summary>
    public IReadOnlyDictionary<ulong, string> LatestNames(IEnumerable<ulong> userIds)
    {
        var ids = userIds.Select(id => (long)id).Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<ulong, string>();
        using var c = db.Open();
        var names = new Dictionary<ulong, string>();
        // Oldest first, so the last row per player wins.
        foreach (var (userId, name) in c.Query<(long UserId, string Name)>(
                     "SELECT user_id AS UserId, user_name AS Name FROM votes WHERE user_name <> '' AND user_id IN @ids ORDER BY voted_at, rowid", new { ids }))
            names[(ulong)userId] = name;
        return names;
    }

    /// <summary>Weeks before <paramref name="weekStart"/> that have results but no summary yet, oldest first.</summary>
    public IReadOnlyList<string> UnclosedWeeksBefore(string weekStart)
    {
        using var c = db.Open();
        return c.Query<string>("""
            SELECT DISTINCT week_start FROM round_results
            WHERE week_start < @weekStart AND week_start NOT IN (SELECT week_start FROM closed_weeks)
            ORDER BY week_start
            """, new { weekStart }).AsList();
    }

    /// <summary>One row per voter per revealed round of the week, with what the highlights need.</summary>
    public IReadOnlyList<WeekVote> WeekVotes(string weekStart)
    {
        using var c = db.Open();
        return c.Query<(long UserId, long RoundId, long RevealAt, long Correct, long Bet, long Delta, long? Seconds)>("""
            SELECT rr.user_id AS UserId, rr.round_id AS RoundId, r.reveal_at AS RevealAt,
                   rr.correct AS Correct, rr.bet AS Bet, rr.delta AS Delta,
                   v.first_voted_at - r.posted_at AS Seconds
            FROM round_results rr
            JOIN rounds r ON r.id = rr.round_id
            LEFT JOIN votes v ON v.round_id = rr.round_id AND v.user_id = rr.user_id
            WHERE rr.week_start = @weekStart AND r.reveal_message_id IS NOT NULL
            ORDER BY r.reveal_at, r.id
            """, new { weekStart })
            .Select(x => new WeekVote((ulong)x.UserId, x.RoundId, DateTimeOffset.FromUnixTimeSeconds(x.RevealAt),
                x.Correct != 0, x.Bet != 0, (int)x.Delta, x.Seconds))
            .ToList();
    }

    /// <summary>Changes and info-button use per player, over the revealed rounds of the week.</summary>
    public IReadOnlyList<WeekActivity> WeekActivities(string weekStart)
    {
        using var c = db.Open();
        return c.Query<(long UserId, long Changes, long InfoRounds)>("""
            SELECT user_id AS UserId, SUM(changes) AS Changes, SUM(info_checked) AS InfoRounds
            FROM round_activity
            WHERE round_id IN (SELECT rr.round_id FROM round_results rr JOIN rounds r ON r.id = rr.round_id
                               WHERE rr.week_start = @weekStart AND r.reveal_message_id IS NOT NULL)
            GROUP BY user_id
            """, new { weekStart })
            .Select(x => new WeekActivity((ulong)x.UserId, (int)x.Changes, (int)x.InfoRounds))
            .ToList();
    }

    /// <summary>The messages of revealed ranked rounds that end at or after <paramref name="since"/>, oldest first.</summary>
    public IReadOnlyList<RoundMessages> RankedMessagesSince(DateTimeOffset since)
    {
        using var c = db.Open();
        var reminders = c.Query<(long RoundId, long MessageId)>(
            "SELECT round_id AS RoundId, message_id AS MessageId FROM reminder_messages").ToLookup(x => x.RoundId, x => (ulong)x.MessageId);
        return c.Query<(long Id, long ChannelId, long RevealAt, long? MessageId, long RevealMessageId)>("""
            SELECT id AS Id, channel_id AS ChannelId, reveal_at AS RevealAt, message_id AS MessageId,
                   reveal_message_id AS RevealMessageId
            FROM rounds
            WHERE kind = 'Ranked' AND status = 'Done' AND reveal_message_id IS NOT NULL AND reveal_at >= @since
            ORDER BY reveal_at, id
            """, new { since = since.ToUnixTimeSeconds() })
            .Select(x => new RoundMessages((ulong)x.ChannelId, DateTimeOffset.FromUnixTimeSeconds(x.RevealAt),
                (ulong?)x.MessageId, (ulong)x.RevealMessageId, reminders[x.Id].ToList()))
            .ToList();
    }

    /// <summary>Marks a week done and records its winners for the trophy tally.</summary>
    public void CloseWeek(string weekStart, IReadOnlyList<StandingEntry> winners)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("INSERT OR IGNORE INTO closed_weeks (week_start) VALUES (@weekStart)", new { weekStart }, tx);
        foreach (var w in winners)
            c.Execute("INSERT OR IGNORE INTO weekly_winners (week_start, user_id, points, wins) VALUES (@weekStart, @userId, @points, @wins)",
                new { weekStart, userId = (long)w.UserId, points = w.Points, wins = w.Wins }, tx);
        tx.Commit();
    }

    /// <summary>How many round results and finished weeks are stored (for the confirmation of a wipe).</summary>
    public (int Results, int Players, int Weeks) Counts()
    {
        using var c = db.Open();
        return (c.ExecuteScalar<int>("SELECT COUNT(*) FROM round_results"),
                c.ExecuteScalar<int>("SELECT COUNT(DISTINCT user_id) FROM round_results"),
                c.ExecuteScalar<int>("SELECT COUNT(*) FROM closed_weeks"));
    }

    /// <summary>Deletes all weekly points, wins, finished weeks and the trophy tally. Rounds and votes are kept.</summary>
    public void WipeAll()
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("DELETE FROM round_results", transaction: tx);
        c.Execute("DELETE FROM closed_weeks", transaction: tx);
        c.Execute("DELETE FROM weekly_winners", transaction: tx);
        tx.Commit();
    }

    /// <summary>How many weeks a player has won. Tallied for later; not shown anywhere yet.</summary>
    public int TrophyCount(ulong userId)
    {
        using var c = db.Open();
        return c.ExecuteScalar<int>("SELECT COUNT(*) FROM weekly_winners WHERE user_id = @userId", new { userId = (long)userId });
    }
}
