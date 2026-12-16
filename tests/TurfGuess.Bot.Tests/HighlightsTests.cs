using Dapper;
using TurfGuess.Bot.Data;
using TurfGuess.Bot.Game;
using TurfGuess.Core.Grid;

namespace TurfGuess.Bot.Tests;

public class HighlightRulesTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");
    private const string Week = "2026-11-02";

    /// <summary>A vote in the round revealed on the given day of the week (1 = Monday).</summary>
    private static WeekVote Vote(ulong user, int day, bool correct = false, bool bet = false, int delta = 0, long? seconds = 600) =>
        new(user, day, new DateTimeOffset(2026, 11, 1 + day, 8, 0, 0, TimeSpan.Zero), correct, bet, delta, seconds);

    private static IEnumerable<WeekVote> AllWeek(ulong user, long? seconds = 600, bool correct = false, bool bet = false) =>
        Enumerable.Range(1, 7).Select(d => Vote(user, d, correct, bet, seconds: seconds));

    private static IReadOnlyList<Highlight> Eligible(IEnumerable<WeekVote> votes, IEnumerable<WeekActivity>? activities = null,
        Dictionary<ulong, int>? reactions = null) =>
        Highlights.Eligible(votes.OrderBy(v => v.RevealAt).ToList(), activities?.ToList() ?? [], reactions ?? [], Zone);

    private static IReadOnlyList<ulong>? Winners(IReadOnlyList<Highlight> found, Award award) =>
        found.SingleOrDefault(h => h.Award == award)?.UserIds;

    [Fact]
    public void Speed_awards_need_all_seven_days_and_two_such_players()
    {
        var found = Eligible([.. AllWeek(1, 100), .. AllWeek(2, 900), Vote(3, 1, seconds: 1)]);
        Assert.Equal([1UL], Winners(found, Award.Speedster)); // player 3 was faster but missed six days
        Assert.Equal([2UL], Winners(found, Award.Thinker));

        var alone = Eligible([.. AllWeek(1, 100), Vote(3, 1, seconds: 1)]);
        Assert.Null(Winners(alone, Award.Speedster));
        Assert.Null(Winners(alone, Award.Thinker));
    }

    [Fact]
    public void A_vote_without_a_recorded_first_time_rules_a_player_out_of_the_speed_awards()
    {
        var votes = AllWeek(1, 100).ToList();
        votes[0] = votes[0] with { SecondsToVote = null };

        var found = Eligible([.. votes, .. AllWeek(2, 900), .. AllWeek(3, 500)]);
        Assert.Equal([3UL], Winners(found, Award.Speedster));
    }

    [Fact]
    public void The_gambler_bet_the_least_over_at_least_four_days_and_never_ties()
    {
        var four = (ulong user, int bets) => Enumerable.Range(1, 4).Select(d => Vote(user, d, bet: d <= bets));

        Assert.Equal([2UL], Winners(Eligible([.. four(1, 2), .. four(2, 1), Vote(3, 1)]), Award.CalculatedGambler));
        Assert.Null(Winners(Eligible([.. four(1, 1), .. four(2, 1)]), Award.CalculatedGambler));
    }

    [Fact]
    public void Two_tied_players_share_an_award_and_three_get_none()
    {
        var two = Eligible([Vote(1, 1), Vote(2, 1), Vote(3, 1)], reactions: new() { [1] = 4, [2] = 4, [3] = 1 });
        Assert.Equal([1UL, 2UL], Winners(two, Award.Expressive));

        var three = Eligible([Vote(1, 1), Vote(2, 1), Vote(3, 1)], reactions: new() { [1] = 4, [2] = 4, [3] = 4 });
        Assert.Null(Winners(three, Award.Expressive));
    }

    [Fact]
    public void Info_changes_and_reactions_only_count_for_voters_and_need_to_be_above_zero()
    {
        var found = Eligible([Vote(1, 1), Vote(2, 1)],
            [new WeekActivity(1, Changes: 0, InfoRounds: 2), new WeekActivity(2, Changes: 3, InfoRounds: 0), new WeekActivity(9, 10, 10)],
            new() { [9] = 5 });

        Assert.Equal([1UL], Winners(found, Award.Strategist));
        Assert.Equal([2UL], Winners(found, Award.Analyst));
        Assert.Null(Winners(found, Award.Expressive));
    }

    [Fact]
    public void The_risk_taker_lost_the_most_points_on_bets()
    {
        var found = Eligible([
            Vote(1, 1, bet: true, delta: -3), Vote(1, 2, bet: true, delta: -2),
            Vote(2, 1, bet: true, delta: -4), Vote(2, 2, correct: true, bet: true, delta: 8),
        ]);
        Assert.Equal([1UL], Winners(found, Award.RiskTaker));
        Assert.Null(Winners(Eligible([Vote(1, 1, bet: true, delta: 0)]), Award.RiskTaker));
    }

    [Fact]
    public void The_sniper_streak_is_the_one_the_week_ends_with()
    {
        var found = Eligible([
            // Three right, then a wrong one, then one right: ends the week on 1.
            Vote(1, 1, true), Vote(1, 2, true), Vote(1, 3, true), Vote(1, 4), Vote(1, 5, true),
            // Two right at the end, with a skipped day in between.
            Vote(2, 1), Vote(2, 3, true), Vote(2, 6, true),
        ]);
        Assert.Equal([2UL], Winners(found, Award.Sniper));
        Assert.Null(Winners(Eligible([Vote(1, 1), Vote(1, 2, true)]), Award.Sniper));
        Assert.Null(Winners(Eligible([Vote(1, 1), Vote(1, 2)]), Award.Sniper));       // wrong guesses don't count
    }

    [Fact]
    public void At_most_three_awards_are_drawn_the_same_way_for_the_same_week()
    {
        var all = Enum.GetValues<Award>().Select(a => new Highlight(a, [1])).ToList();

        var picked = Highlights.Pick(all, Week);
        Assert.Equal(3, picked.Count);
        Assert.Equal(picked.Select(h => h.Award).Order(), picked.Select(h => h.Award));
        Assert.Equal(picked, Highlights.Pick(all, Week));

        var weeks = Enumerable.Range(0, 20).Select(i => new DateOnly(2026, 1, 5).AddDays(7 * i).ToString("yyyy-MM-dd"));
        Assert.Equal(all.Count, weeks.SelectMany(w => Highlights.Pick(all, w)).Select(h => h.Award).Distinct().Count());

        Assert.Single(Highlights.Pick([all[0]], Week));
    }

    [Fact]
    public void Reactions_count_on_the_weeks_messages_except_its_last_reveal()
    {
        RoundMessages Round(int day, ulong id, params ulong[] reminders) =>
            new(5, new DateTimeOffset(2026, 11, day, 8, 0, 0, TimeSpan.Zero), id, id + 100, reminders);

        // 1 November is the last reveal of the week before; 3 and 8 November are this week; the 9th is the next.
        var messages = Highlights.ReactionMessages(
            [Round(1, 1), Round(3, 2, 50), Round(8, 3), Round(9, 4)], Week, Zone);

        Assert.Equal(new ulong[] { 101, 2, 50, 102, 3 }, messages.Select(m => m.MessageId));
    }

    [Fact]
    public void The_summary_lists_the_awards_and_stays_within_a_message()
    {
        var standings = Enumerable.Range(1, 80).Select(i => new StandingEntry((ulong)i, 200 - i, 3)).ToList();
        var names = standings.ToDictionary(s => s.UserId, s => new string('x', 30));
        const ulong big = 900_000_000_000_000_000;
        Highlight[] highlights = [new(Award.Speedster, [big]), new(Award.CalculatedGambler, [big]), new(Award.Sniper, [big, big + 1])];

        string text = MessageText.WeekSummary(Week, standings, names, highlights)!;

        Assert.True(text.Length <= MessageText.DiscordMessageLimit, $"{text.Length} characters");
        Assert.Contains($"✨ **Highlights**\n🥇 **Speedster** <@{big}> · fastest to vote\n", text);
        Assert.Contains($"🥇 **Sniper** <@{big}> and <@{big + 1}> · longest win streak this week\n\n📊 **Final standings**", text);
        Assert.DoesNotContain("Highlights", MessageText.WeekSummary(Week, standings, names)!);
    }
}

public class HighlightRoundTests
{
    private static readonly TimeZoneInfo Amsterdam = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");

    private static DateTimeOffset Local(int d, int h)
    {
        var dt = new DateTime(2026, 11, d, h, 0, 0);
        return new DateTimeOffset(dt, Amsterdam.GetUtcOffset(dt));
    }

    private static (long Changes, long Info) Activity(TestEnvironment env, long roundId, ulong user)
    {
        using var c = env.Database.Open();
        return c.QuerySingleOrDefault<(long, long)>(
            "SELECT changes, info_checked FROM round_activity WHERE round_id = @roundId AND user_id = @user",
            new { roundId, user = (long)user });
    }

    [Fact]
    public async Task Changes_and_info_use_are_recorded_only_while_the_round_is_open()
    {
        using var env = new TestEnvironment();
        await env.Rounds.AdvanceAsync(Local(5, 12), default);
        var round = env.Repo.GetActive()!;

        env.Votes.ToggleBet(round.Id, 1, "ann"); // before the first vote: a choice, not a change
        env.Votes.Cast(round.Id, 1, "ann", Side.Left);
        env.Votes.Cast(round.Id, 1, "ann", Side.Left);  // same team again
        env.Votes.Cast(round.Id, 1, "ann", Side.Right); // change 1
        env.Votes.ToggleBet(round.Id, 1, "ann");        // change 2
        env.Votes.InfoChecked(round.Id, 1);
        env.Votes.InfoChecked(round.Id, 1);
        Assert.Equal((2L, 1L), Activity(env, round.Id, 1));

        await env.Rounds.AdvanceAsync(Local(6, 9), default);
        env.Votes.InfoChecked(round.Id, 2);
        env.Votes.Cast(round.Id, 1, "ann", Side.Left);
        env.Votes.ToggleBet(round.Id, 1, "ann");
        Assert.Equal((2L, 1L), Activity(env, round.Id, 1));
        Assert.Equal((0L, 0L), Activity(env, round.Id, 2));
    }

    /// <summary>Round 1 is revealed on Saturday 7 November and round 2 on Sunday the 8th, which closes week 45.</summary>
    private static async Task<(ulong Round1, ulong Reveal1, ulong Round2)> PlayWeekendAsync(TestEnvironment env)
    {
        await env.Rounds.AdvanceAsync(Local(6, 12), default);
        var first = env.Repo.GetActive()!;
        env.Votes.Cast(first.Id, 1, "ann", first.WinnerSide);
        env.Votes.InfoChecked(first.Id, 1);
        await env.Rounds.AdvanceAsync(Local(7, 9), default);

        var second = env.Repo.GetActive()!;
        env.Votes.Cast(second.Id, 1, "ann", second.WinnerSide);
        await env.Rounds.AdvanceAsync(Local(8, 9), default);

        first = env.Repo.Get(first.Id)!;
        return ((ulong)first.MessageId!, (ulong)first.RevealMessageId!, (ulong)env.Repo.Get(second.Id)!.MessageId!);
    }

    [Fact]
    public async Task The_week_summary_shows_the_awards_and_reads_reactions_from_the_weeks_messages()
    {
        using var env = new TestEnvironment();
        env.Channel.Reactions[1] = 2;

        var (round1, reveal1, round2) = await PlayWeekendAsync(env);

        string summary = Assert.Single(env.Channel.WeekSummaries);
        Assert.Contains("✨ **Highlights**", summary);
        Assert.Contains("<@1> · ", summary);
        Assert.Equal(new[] { round1, reveal1, round2 }, env.Channel.ReactionReads.Select(m => m.MessageId));
    }

    [Fact]
    public async Task Unreadable_reactions_only_drop_that_award()
    {
        using var env = new TestEnvironment();
        env.Channel.FailReactions = true;

        await PlayWeekendAsync(env);

        string summary = Assert.Single(env.Channel.WeekSummaries);
        Assert.Contains("✨ **Highlights**", summary);
        Assert.DoesNotContain("Expressive", summary);
        Assert.Contains(env.Log.Messages, m => m.Contains("couldn't read the reactions"));
    }

    [Fact]
    public async Task An_older_database_gets_the_new_columns_and_tables()
    {
        using var env = new TestEnvironment();
        using (var c = env.Database.Open())
            c.Execute("ALTER TABLE votes DROP COLUMN first_voted_at; DROP TABLE round_activity; DROP TABLE reminder_messages;");

        env.Database.EnsureSchema();

        await env.Rounds.AdvanceAsync(Local(5, 12), default);
        var round = env.Repo.GetActive()!;
        Assert.Equal(VoteResult.Accepted, env.Votes.Cast(round.Id, 1, "ann", Side.Left));
        env.Votes.InfoChecked(round.Id, 1);
    }
}
