using TurfGuess.Bot.Data;
using TurfGuess.Bot.Game;
using TurfGuess.Core.Grid;

namespace TurfGuess.Bot.Tests;

/// <summary>/turf standings and /turf all-time: the weekly standings and the all-time win/loss record.</summary>
public class StandingsTests
{
    private static readonly TimeZoneInfo Amsterdam = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");

    private static DateTimeOffset Local(int d, int h)
    {
        var dt = new DateTime(2026, 11, d, h, 0, 0);
        return new DateTimeOffset(dt, Amsterdam.GetUtcOffset(dt));
    }

    private static readonly IReadOnlyDictionary<ulong, string> NoNames = new Dictionary<ulong, string>();

    [Fact]
    public async Task All_time_counts_ranked_and_regular_wins_and_losses_per_player()
    {
        using var env = new TestEnvironment();

        // A ranked round: ann right, bo wrong.
        await env.Rounds.AdvanceAsync(Local(10, 12), default);
        var ranked = env.Repo.GetActive()!;
        env.Votes.Cast(ranked.Id, 1, "ann", ranked.WinnerSide);
        env.Votes.Cast(ranked.Id, 2, "bo", ranked.WinnerSide.Opposite());
        await env.Rounds.AdvanceAsync(Local(11, 9), default);

        // A regular battle: ann wrong, bo right.
        var (battle, _) = await env.Rounds.StartBattleAsync(1, false, Local(11, 12), default);
        env.Votes.Cast(battle.Id, 1, "ann", battle.WinnerSide.Opposite());
        env.Votes.Cast(battle.Id, 2, "bo", battle.WinnerSide);
        await env.Rounds.AdvanceAsync(Local(11, 13), default);

        var all = env.Scores.AllTime();

        Assert.Equal(new AllTimeEntry(1, 0, 1, 0, 0, 1, RankedStreak: 1, RegularStreak: -1), all.Single(e => e.UserId == 1));
        Assert.Equal(new AllTimeEntry(2, 0, 0, 1, 1, 0, RankedStreak: -1, RegularStreak: 1), all.Single(e => e.UserId == 2));
    }

    /// <summary>
    /// Plays one round that the left team wins, revealing at <paramref name="revealAt"/>: opens it, casts the votes
    /// (user id, whether the guess was right) and closes the voting. With <paramref name="done"/> it is also marked
    /// as revealed; without, it is left as a round whose reveal is being posted right now.
    /// </summary>
    private static long Play(TestEnvironment env, RoundKind kind, long revealAt, (ulong User, bool Correct)[] votes, bool done = true)
    {
        long id = env.Repo.Insert(new RoundRecord
        {
            ChannelId = 1, Seed = 5, GeneratorVersion = 1, CreatedAt = 100, RevealAt = revealAt, Kind = kind,
            LeftName = "Pink", LeftColor = "#E0559A", LeftEmoji = "P", RightName = "Green", RightColor = "#2E7D32", RightEmoji = "G",
            Winner = "left", WinnerShare = 0.52, ShareLeft = 0.47, ShareRight = 0.43, Unpainted = 0.10,
        });
        env.Repo.MarkOpen(id, 77, 150);
        foreach (var (user, correct) in votes)
            Assert.True(env.Repo.TryUpsertVote(id, (long)user, $"user{user}", correct ? Side.Left : Side.Right, 160));
        env.Repo.MarkRevealed(id);
        if (done) env.Repo.MarkDone(id, 78);
        return id;
    }

    [Fact]
    public void A_streak_counts_guesses_with_the_same_outcome_in_a_row()
    {
        using var env = new TestEnvironment();
        Play(env, RoundKind.Ranked, 200, [(1, true), (2, true), (3, true), (4, true)]);
        Play(env, RoundKind.Ranked, 300, [(1, true), (2, true)]);                          // user 3 and 4 skip this one
        Play(env, RoundKind.Ranked, 400, [(1, true), (2, false), (3, true)]);              // user 2 slips up
        Play(env, RoundKind.Ranked, 500, [(1, true), (2, true), (4, false)]);              // user 4 gets it wrong last

        var streaks = env.Scores.Streaks(RoundKind.Ranked, [1, 2, 3, 4, 5]);

        Assert.Equal(4, streaks[1]);
        Assert.Equal(1, streaks[2]);            // reset in round 3, right again in round 4
        Assert.Equal(2, streaks[3]);            // skipping round 2 doesn't break it
        Assert.Equal(-1, streaks[4]);           // wrong last: the win streak is gone
        Assert.False(streaks.ContainsKey(5));   // never voted
    }

    [Fact]
    public void Ranked_and_regular_streaks_are_tracked_separately()
    {
        using var env = new TestEnvironment();
        Play(env, RoundKind.Ranked, 200, [(1, true)]);
        Play(env, RoundKind.Regular, 250, [(1, true)]);
        Play(env, RoundKind.Ranked, 300, [(1, true)]);
        Play(env, RoundKind.Regular, 350, [(1, false)]);   // a wrong regular guess doesn't touch the ranked streak

        Assert.Equal(2, env.Scores.Streaks(RoundKind.Ranked, [1])[1]);
        Assert.Equal(-1, env.Scores.Streaks(RoundKind.Regular, [1])[1]);
        var entry = env.Scores.AllTime().Single();
        Assert.Equal((2, -1), (entry.RankedStreak, entry.RegularStreak));
    }

    [Fact]
    public void Wrong_guesses_in_a_row_build_a_loss_streak_until_a_right_one()
    {
        using var env = new TestEnvironment();
        long week = 7 * 24 * 3600;
        Play(env, RoundKind.Ranked, 200, [(1, false), (2, false)]);
        Play(env, RoundKind.Ranked, 300, [(2, false)]);                    // user 1 skips this one
        Play(env, RoundKind.Ranked, 200 + week, [(1, false), (2, true)]);  // a week later

        var streaks = env.Scores.Streaks(RoundKind.Ranked, [1, 2]);

        Assert.Equal(-2, streaks[1]);           // carries over skipped rounds and weeks
        Assert.Equal(1, streaks[2]);            // a right guess ends the loss streak
    }

    [Fact]
    public void Loss_streaks_show_from_two_in_a_row_with_their_own_legend()
    {
        var names = new Dictionary<ulong, string> { [1] = "Ann", [2] = "Bo" };

        string table = MessageText.WeeklyStandings("2026-11-09", [new(1, 14, 5, Streak: -3), new(2, 11, 4, Streak: -1)], names);
        Assert.Contains("14     5  3🧊", table);
        Assert.DoesNotContain("1🧊", table);
        Assert.Contains("🧊 = ranked streak of wrong guesses", table);
        Assert.DoesNotContain("🔥", table);

        string both = MessageText.WeeklyStandings("2026-11-09", [new(1, 14, 5, Streak: 2), new(2, 11, 4, Streak: -2)], names);
        Assert.Contains("🔥 = ranked streak of right guesses · 🧊 = ranked streak of wrong guesses", both);

        var all = MessageText.AllTimeStandings([new AllTimeEntry(1, 0, 2, 8, 5, 5, RankedStreak: -4, RegularStreak: 2)], names);
        Assert.Contains("4🧊", all);
        Assert.Contains("2🔥", all);
        Assert.Contains("🔥 / 🧊 = current streak of right / wrong guesses", all);

        Assert.Equal("2W-8L    20% 12🧊", MessageText.RecordCell(2, 8, -12));
        Assert.Equal("2W-8L    20%", MessageText.RecordCell(2, 8, -1));
    }

    [Fact]
    public void A_round_being_revealed_only_counts_when_asked_for()
    {
        using var env = new TestEnvironment();
        Play(env, RoundKind.Ranked, 200, [(1, true)]);
        long now = Play(env, RoundKind.Ranked, 300, [(1, true)], done: false);   // voting closed, the reveal is being posted

        Assert.Equal(1, env.Scores.Streaks(RoundKind.Ranked, [1])[1]);
        Assert.Equal(2, env.Scores.Streaks(RoundKind.Ranked, [1], includeRoundId: now)[1]);
        Assert.Equal(2, env.Scores.WithStreaks([new StandingEntry(1, 6, 2)], includeRoundId: now).Single().Streak);
    }

    [Fact]
    public void Streaks_show_from_two_in_a_row_in_the_reveal_and_both_tables()
    {
        var names = new Dictionary<ulong, string> { [1] = "Ann", [2] = "Bo", [3] = "Cy" };
        var standings = new List<StandingEntry> { new(1, 14, 5, Streak: 3), new(2, 11, 4, Streak: 1), new(3, 9, 5) };

        string table = MessageText.WeeklyStandings("2026-11-09", standings, names);
        Assert.Contains("Streak", table);
        Assert.Contains("14     5  3🔥", table);
        Assert.DoesNotContain("1🔥", table);                       // a streak of 1 is not shown
        Assert.Contains("🔥 = ranked streak of right guesses", table);

        var all = MessageText.AllTimeStandings([new AllTimeEntry(1, 2, 8, 2, 5, 5, RankedStreak: 4, RegularStreak: 2),
                                                new AllTimeEntry(2, 0, 3, 3, 1, 0, RankedStreak: 1, RegularStreak: 1)], names);
        Assert.Contains("4🔥", all);
        Assert.Contains("2🔥", all);
        Assert.DoesNotContain("1🔥", all);

        Assert.Equal("8W-2L    80% 12🔥", MessageText.RecordCell(8, 2, 12));
        Assert.Equal("8W-2L    80%", MessageText.RecordCell(8, 2, 1));
    }

    [Fact]
    public async Task All_time_ignores_open_and_cancelled_rounds()
    {
        using var env = new TestEnvironment();
        await env.Rounds.AdvanceAsync(Local(10, 12), default);
        var round = env.Repo.GetActive()!;
        env.Votes.Cast(round.Id, 1, "ann", round.WinnerSide);
        Assert.Empty(env.Scores.AllTime());                      // still open

        await env.Rounds.ResetRoundAsync(default);               // cancelled, never revealed
        Assert.Empty(env.Scores.AllTime());
    }

    [Fact]
    public async Task Latest_names_use_the_name_of_each_players_most_recent_vote()
    {
        using var env = new TestEnvironment();
        await env.Rounds.AdvanceAsync(Local(10, 12), default);
        var first = env.Repo.GetActive()!;
        env.Votes.Cast(first.Id, 1, "old_name", first.WinnerSide);
        env.Votes.Cast(first.Id, 2, "bo", first.WinnerSide);
        await env.Rounds.AdvanceAsync(Local(11, 9), default);
        var second = env.Repo.GetActive()!;
        env.Votes.Cast(second.Id, 1, "new_name", second.WinnerSide);

        var names = env.Scores.LatestNames([1, 2, 3]);

        Assert.Equal("new_name", names[1]);
        Assert.Equal("bo", names[2]);
        Assert.False(names.ContainsKey(3));
    }

    [Fact]
    public void All_time_is_a_code_block_table_ranked_by_trophies_then_ranked_wins()
    {
        var names = new Dictionary<ulong, string> { [1] = "ann", [2] = "bo" };
        var text = MessageText.AllTimeStandings([
            new AllTimeEntry(1, 2, 5, 5, 0, 0),
            new AllTimeEntry(2, 1, 9, 1, 3, 1),
        ], names);

        var lines = text.Split('\n');
        Assert.StartsWith("🏛️ **All-time standings**", lines[0]);
        Assert.Equal("```", lines[1]);
        Assert.Equal($"  #  {"Player",-24} {"Tr",2}  {"Ranked",-17}  Regular", lines[2]);
        Assert.Equal($"  1  {"ann",-24}  2  {"5W-5L    50%",-17}  -", lines[3]);
        Assert.Equal($"  2  {"bo",-24}  1  {"9W-1L    90%",-17}  3W-1L    75%", lines[4]);
        Assert.Equal("```", lines[5]);
    }

    [Fact]
    public void Names_are_cut_to_24_characters_with_dots_and_cannot_break_the_table()
    {
        var names = new Dictionary<ulong, string>
        {
            [1] = "TheLongestUsernameEverMade_xX",   // 29 characters
            [2] = "exactly_24_characters_abc",       // 25: one too many
            [3] = "twenty_four_characters_ab",       // 25 as well, checked below
            [4] = "a`b\nc",
        };

        string cut = MessageText.ShortName(names, 1);
        Assert.Equal("TheLongestUsernameEve...", cut);
        Assert.Equal(MessageText.NameWidth, cut.Length);
        Assert.Equal("exactly_24_characters...", MessageText.ShortName(names, 2));
        Assert.Equal("a'b c", MessageText.ShortName(names, 4));
        Assert.Equal("123", MessageText.ShortName(names, 123));   // unknown name: the id
        Assert.Equal("exactly_24_characters_ab", MessageText.ShortName(
            new Dictionary<ulong, string> { [9] = "exactly_24_characters_ab" }, 9));   // exactly 24 is kept
    }

    [Fact]
    public void Standings_are_cut_to_fit_one_message_and_count_the_rest()
    {
        var many = Enumerable.Range(1, 200).Select(i => new AllTimeEntry((ulong)i, 0, 10, 10, 10, 10)).ToList();
        var names = many.ToDictionary(e => e.UserId, e => $"player_with_a_long_name_{e.UserId}");

        var text = MessageText.AllTimeStandings(many, names);

        Assert.True(text.Length <= 2000, $"{text.Length} characters");
        Assert.Matches(@"…and \d+ more", text);
        Assert.Equal(2, text.Split("```").Length - 1);   // the table stays one closed code block
    }

    [Fact]
    public void Empty_standings_say_so()
    {
        Assert.Contains("Nobody has scored yet", MessageText.WeeklyStandings("2026-11-09", [], NoNames));
        Assert.Contains("No round has been revealed yet", MessageText.AllTimeStandings([], NoNames));
    }

    [Fact]
    public void Weekly_standings_show_places_points_wins_and_mark_the_leader()
    {
        var names = new Dictionary<ulong, string> { [1] = "ann", [2] = "bo" };
        var text = MessageText.WeeklyStandings("2026-11-09", [new StandingEntry(1, 6, 2), new StandingEntry(2, 3, 1)], names);

        var lines = text.Split('\n');
        Assert.StartsWith($"📊 **Weekly standings · Week {Weekly.WeekNumber("2026-11-09")}**", lines[0]);
        Assert.Equal($"  #  {"Player",-24}  {"Pts",4}  {"Wins",4}  Streak", lines[2]);
        Assert.Equal($"* 1  {"ann",-24}     6     2", lines[3]);
        Assert.Equal($"  2  {"bo",-24}     3     1", lines[4]);
        Assert.Contains("* leading the week", text);
    }
}
