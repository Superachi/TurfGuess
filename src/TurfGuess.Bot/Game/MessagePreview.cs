using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TurfGuess.Bot.Data;
using TurfGuess.Bot.Options;
using TurfGuess.Core;
using TurfGuess.Core.Grid;
using TurfGuess.Core.Render;

namespace TurfGuess.Bot.Game;

/// <summary>
/// Prints every message the bot sends for one sample round, built from a real generated round
/// and the same <see cref="MessageText"/> the bot uses. No Discord connection or token needed.
/// Run with: <c>dotnet run --project src/TurfGuess.Bot -- --preview-messages [--seed N] [--raw]</c>.
/// </summary>
public static partial class MessagePreview
{
    private const long SampleRoundId = 12;
    private const ulong SampleRevealMessageId = 1234567890;

    // Ranked rounds and regular battles are counted separately, so the two sample numbers differ.
    private const long SampleRankedNumber = 5;
    private const long SampleBattleNumber = 3;

    /// <param name="raw">Show the exact markup sent to Discord instead of resolving mentions and timestamps.</param>
    public static string Render(BotOptions options, ulong seed, DateTimeOffset now, bool raw)
    {
        var generated = RoundGenerator.Generate(seed, options.Generator);
        var style = ColorPairs.Pick(seed, options.EffectiveColorPairs, options.Game.Name);
        var revealAt = RoundSchedule.RevealAt(now, options.Game.ParsedRoundTime, options.Game.ParsedTimeZone, false, TimeSpan.Zero);

        var round = new RoundRecord
        {
            Id = SampleRoundId, Number = SampleRankedNumber,
            Status = RoundStatus.Open,
            Seed = (long)seed,
            RevealAt = revealAt.ToUnixTimeSeconds(),
            LeftName = style.Left.Name, LeftColor = style.Left.Color, LeftEmoji = style.Left.Emoji,
            RightName = style.Right.Name, RightColor = style.Right.Color, RightEmoji = style.Right.Emoji,
            Winner = SideCodec.Format(generated.Score.Winner),
            WinnerShare = generated.Score.WinnerShare,
            ShareLeft = generated.Score.CoverageLeft,
            ShareRight = generated.Score.CoverageRight,
            Unpainted = generated.Score.UnpaintedShare,
        };

        // Sample votes: 11 players, 7 of them right. Players 1, 3 and 9 are betting.
        var winner = round.WinnerSide;
        int points = MessageText.PointsFor(round, options.Generator.Difficulty);
        var ids = Enumerable.Range(1, 11).Select(i => 100_000_000_000_000_000UL + (ulong)i).ToList();
        var bettors = new[] { 0, 2, 8 };
        var voters = ids.Select((id, i) => new Voter(id, bettors.Contains(i))).ToList();
        PlayerOutcome Outcome(int i, bool correct) =>
            new(ids[i], bettors.Contains(i), Weekly.RawDelta(points, correct, bettors.Contains(i)));
        var winners = Enumerable.Range(0, 7).Select(i => Outcome(i, true)).ToList();
        var losers = Enumerable.Range(7, 4).Select(i => Outcome(i, false)).ToList();
        // The sample round reveals in this week; the weekly summary below is the one for the week before it.
        string weekStart = Weekly.WeekStart(round.RevealAtTime, options.Game.ParsedTimeZone);
        string lastWeekStart = DateOnly.ParseExact(weekStart, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var standings = new List<StandingEntry>
        {
            new(ids[0], 14, 5, Streak: 3), new(ids[1], 11, 4, Streak: 1), new(ids[2], 11, 3, Streak: 2), new(ids[3], 9, 5),
            new(ids[4], 7, 3), new(ids[5], 6, 3, Streak: 4), new(ids[6], 4, 2), new(ids[7], 3, 1, Streak: -2), new(ids[8], 2, 1),
        };
        var summary = new RevealSummary(winner == Side.Left ? 7 : 4, winner == Side.Left ? 4 : 7, winners, losers, standings, Weekly.WeekNumber(weekStart));

        string Stamp(RoundRecord r) => TimeZoneInfo.ConvertTime(r.RevealAtTime, options.Game.ParsedTimeZone)
            .ToString("d MMMM yyyy HH:mm", CultureInfo.InvariantCulture); // Discord shows the footer timestamp in the viewer's own time zone
        string Show(string text) => raw ? text : Humanize(text, options.Game.ParsedTimeZone, now);
        string buttons(bool disabled) =>
            $"[ {round.LeftEmoji} {round.LeftName} ]  [ {round.RightEmoji} {round.RightName} ]  [ {MessageText.BetButtonEmoji} {MessageText.BetButtonLabel} ]  [ {MessageText.InfoButtonEmoji} {MessageText.InfoButtonLabel} ]" +
            (disabled ? "  (disabled)" : "");

        var sb = new StringBuilder();
        sb.AppendLine($"Sample round: seed {seed}, {round.LeftName} vs {round.RightName}, {round.TeamName(winner)} wins with " +
                      $"{(round.WinnerShare * 100).ToString("0.00", CultureInfo.InvariantCulture)}% of the painted floor.");
        sb.AppendLine(raw ? "Showing the raw markup sent to Discord." : "Mentions and timestamps are shown as Discord would display them (run with --raw for the markup).");
        sb.AppendLine();

        Section(sb, "1. Round message (posted at the round time)");
        Embed(sb, MessageText.RoundTitle(round),
            Show(MessageText.RoundDescription(round, options.Game.ShowVoteCount ? [] : null, closed: false, difficulty: options.Generator.Difficulty)),
            $"round_{round.Id}.png", MessageText.RoundFooter(round, options.Game.ParsedTimeZone), Stamp(round));
        sb.AppendLine($"Buttons: {buttons(false)}");
        sb.AppendLine();

        Section(sb, "2. Vote confirmation (only the voter sees this)");
        Messages(sb,
            Show(MessageText.VoteAccepted(round, Side.Left)),
            Show(MessageText.VoteAccepted(round, Side.Left, bet: true, difficulty: options.Generator.Difficulty)));

        Section(sb, "2b. Pressing the Bet button (only the player sees this)");
        Messages(sb,
            Show(MessageText.BetToggled(round, bet: true, hasVoted: true, options.Generator.Difficulty)),
            Show(MessageText.BetToggled(round, bet: true, hasVoted: false, options.Generator.Difficulty)),
            Show(MessageText.BetToggled(round, bet: false, hasVoted: true, options.Generator.Difficulty)));

        Section(sb, "2c. Pressing the Info button (only the player sees this)");
        var difficulty = options.Generator.Difficulty;
        Messages(sb,
            "Voted, bet on:\n" + Show(MessageText.MyVoteInfo(round, Side.Left, bet: true, difficulty)),
            "Voted, no bet:\n" + Show(MessageText.MyVoteInfo(round, Side.Right, bet: false, difficulty)),
            "Not voted yet, bet on:\n" + Show(MessageText.MyVoteInfo(round, null, bet: true, difficulty)),
            "Not voted yet, no bet:\n" + Show(MessageText.MyVoteInfo(round, null, bet: false, difficulty)));

        Section(sb, "3. Round message, live voter list (edited at most every " +
                    $"{options.Discord.VoteCountInterval.TotalSeconds:0} s)");
        sb.AppendLine(Show(MessageText.RoundDescription(round, voters, closed: false, difficulty: options.Generator.Difficulty)));
        sb.AppendLine();

        Section(sb, "3b. \"Now or never\" reminder (posted automatically before the reveal, or by /turf-admin remind)");
        const string sampleLink = "https://discord.com/channels/1/2/3";
        Messages(sb,
            Show(MessageText.Reminder(round, 60, sampleLink)) + "  (nobody has voted yet)",
            Show(MessageText.Reminder(round, 60, sampleLink, leftVotes: 1, rightVotes: 0, previous: (7, 3))) + "  (one voter)",
            Show(MessageText.Reminder(round, 60, sampleLink, leftVotes: 4, rightVotes: 4, previous: (7, 3))) + "  (an even vote)",
            Show(MessageText.Reminder(round, 60, sampleLink, leftVotes: 3, rightVotes: 5, previous: (7, 3))) + "  (one color favoured)",
            Show(MessageText.Reminder(round, 15, sampleLink, leftVotes: 1, rightVotes: 11, previous: (1, 1))) + "  (one color favoured heavily)");

        Section(sb, "4. Clicking after voting closed (only the clicker sees this)");
        sb.AppendLine(MessageText.VotingClosed);
        sb.AppendLine();

        Section(sb, "5. Round message after the reveal");
        Embed(sb, MessageText.RoundTitle(round),
            Show(MessageText.RoundDescription(round, options.Game.ShowVoteCount ? voters : null, closed: true, difficulty: options.Generator.Difficulty)),
            $"round_{round.Id}.png", MessageText.RoundFooter(round, options.Game.ParsedTimeZone), Stamp(round));
        sb.AppendLine($"Buttons: {buttons(true)}");
        sb.AppendLine();

        Section(sb, $"6. Reveal (embed in {round.TeamName(winner)}'s color {(winner == Side.Left ? round.LeftColor : round.RightColor)}, no pings)");
        Embed(sb, null, Show(MessageText.Reveal(round, summary, options.Game.MaxListedWinners)),
            $"reveal_{round.Id}.png", MessageText.RevealFooter(round));
        sb.AppendLine();

        var tableNames = ids.Select((id, i) => (id, name: $"Player{i + 1}")).ToDictionary(x => x.id, x => x.name);
        tableNames[ids[2]] = "TheLongestUsernameEverMade_xX"; // shows how long names are cut

        Section(sb, "7. Weekly summary (posted right after the last reveal of a week, no pings)");
        Highlight[] highlights =
        [
            new(Award.Speedster, [ids[1]]),
            new(Award.Sniper, [ids[2], ids[3]]),
            new(Award.RiskTaker, [ids[4]]),
        ];
        sb.AppendLine(Show(MessageText.WeekSummary(lastWeekStart, standings, tableNames, highlights) ?? ""));
        sb.AppendLine();

        // The same sample round, played as a regular battle: 15 minutes, not scored, no Bet button.
        var battle = new RoundRecord
        {
            Id = SampleRoundId + 1, Number = SampleBattleNumber, Status = RoundStatus.Open, Kind = RoundKind.Regular, StartedBy = (long)ids[0],
            Seed = round.Seed, RevealAt = now.AddMinutes(15).ToUnixTimeSeconds(),
            LeftName = round.LeftName, LeftColor = round.LeftColor, LeftEmoji = round.LeftEmoji,
            RightName = round.RightName, RightColor = round.RightColor, RightEmoji = round.RightEmoji,
            Winner = round.Winner, WinnerShare = round.WinnerShare, ShareLeft = round.ShareLeft,
            ShareRight = round.ShareRight, Unpainted = round.Unpainted,
        };
        var publicBattle = new RoundRecord
        {
            Id = battle.Id, Number = battle.Number, Status = battle.Status, Kind = battle.Kind, StartedBy = battle.StartedBy, ShowVotes = true,
            RevealAt = battle.RevealAt, LeftName = battle.LeftName, LeftEmoji = battle.LeftEmoji, RightName = battle.RightName,
            RightEmoji = battle.RightEmoji, Winner = battle.Winner, WinnerShare = battle.WinnerShare,
        };
        var battleVoters = ids.Select((id, i) => new Voter(id, false, i < 6 ? Side.Left : Side.Right)).ToList();
        string battleButtons = $"[ {round.LeftEmoji} {round.LeftName} ]  [ {round.RightEmoji} {round.RightName} ]  [ {MessageText.BattleRevealButtonLabel} ]  [ {MessageText.InfoButtonEmoji} {MessageText.InfoButtonLabel} ]";
        var battleWinners = winners.Select(o => o with { Bet = false, Delta = 0 }).ToList();
        var battleLosers = losers.Select(o => o with { Bet = false, Delta = 0 }).ToList();
        var battleSummary = new RevealSummary(summary.LeftVotes, summary.RightVotes, battleWinners, battleLosers, []);

        Section(sb, "8. /turf battle (only the caller sees these replies)");
        Messages(sb,
            Show(MessageText.BattleStarted(battle, started: true)),
            Show(MessageText.BattleStarted(battle, started: false)) + "  (the command is disabled while a battle runs)",
            Show(MessageText.BattleReusedMessage(battle, "https://discord.com/channels/1/2/3")) + "  (today's battle message was reset)");

        Section(sb, "9. Regular Battle message (15 minutes, not scored, no Bet button)");
        Embed(sb, MessageText.RoundTitle(battle),
            Show(MessageText.RoundDescription(battle, options.Game.ShowVoteCount ? voters.Select(v => v with { Bet = false }).ToList() : null,
                closed: false, difficulty: options.Generator.Difficulty)),
            $"round_{battle.Id}.png", MessageText.RoundFooter(battle, options.Game.ParsedTimeZone), Stamp(battle));
        sb.AppendLine($"Buttons: {battleButtons}");
        sb.AppendLine();

        Section(sb, "9b. Regular Battle with show-votes (who voted for which team)");
        Embed(sb, MessageText.RoundTitle(publicBattle),
            Show(MessageText.RoundDescription(publicBattle, battleVoters, closed: false, difficulty: options.Generator.Difficulty)),
            $"round_{battle.Id}.png", MessageText.RoundFooter(publicBattle, options.Game.ParsedTimeZone), Stamp(publicBattle));
        sb.AppendLine($"Buttons: {battleButtons}");
        sb.AppendLine(Show(MessageText.VoteAccepted(publicBattle, Side.Left)));
        sb.AppendLine();
        sb.AppendLine("Pressing Info (hidden votes / public votes):");
        Messages(sb,
            Show(MessageText.MyVoteInfo(battle, Side.Left, bet: false, options.Generator.Difficulty)),
            Show(MessageText.MyVoteInfo(publicBattle, Side.Left, bet: false, options.Generator.Difficulty)));

        Section(sb, "10. Regular Battle reveal (no points, no weekly standings, no pings)");
        Embed(sb, null, Show(MessageText.Reveal(battle, battleSummary, options.Game.MaxListedWinners, difficulty: options.Generator.Difficulty)),
            $"reveal_{battle.Id}.png", MessageText.RevealFooter(battle));
        sb.AppendLine($"Buttons: [ {MessageText.BattleResetButtonEmoji} {MessageText.BattleResetButtonLabel} ]  (the reveal is written over the battle's own message)");
        sb.AppendLine();
        Messages(sb,
            Show(MessageText.BattleAlreadyRunning(battle)) + "  (pressing Reset while a battle runs)",
            MessageText.BattleSettingUp + "  (Reset or /turf battle pressed while a battle is being drawn; the message shows a disabled [ " + MessageText.BattleSettingUpLabel + " ] button meanwhile)");

        Section(sb, "11. /turf battle-reveal or the Reveal button (only the caller sees these replies)");
        Messages(sb, MessageText.BattleRevealing, MessageText.BattleRevealNotAllowed, MessageText.NoBattleRunning);

        Section(sb, "12. /turf subscribe and /turf unsubscribe (only the caller sees these replies)");
        Messages(sb,
            MessageText.SubscribeConfirmation,
            MessageText.SubscribeNoDms + "  (when the test message couldn't be delivered)",
            MessageText.AlreadySubscribed,
            MessageText.Unsubscribed,
            MessageText.NotSubscribed);

        Section(sb, "13. Direct messages to subscribers");
        sb.AppendLine("Right after subscribing:");
        sb.AppendLine(MessageText.SubscribeTestMessage + "   (plain text)");
        sb.AppendLine();
        sb.AppendLine("Ranked round, guessed right with a bet (card in the winner's color):");
        Card(sb, MessageText.RevealPing(round, correct: true, bet: true, winners[0].Delta, SampleRevealMessageId), Show);
        sb.AppendLine("Ranked round, guessed wrong with a bet:");
        Card(sb, MessageText.RevealPing(round, correct: false, bet: true, losers[1].Delta, SampleRevealMessageId), Show);
        sb.AppendLine("Ranked round, guessed wrong without a bet:");
        Card(sb, MessageText.RevealPing(round, correct: false, bet: false, losers[0].Delta, SampleRevealMessageId), Show);
        sb.AppendLine("Regular battle, guessed right:");
        Card(sb, MessageText.RevealPing(battle, correct: true, bet: false, delta: null, SampleRevealMessageId), Show);

        Section(sb, "14. /turf standings and /turf all-time (only the caller sees these replies)");
        sb.AppendLine(MessageText.WeeklyStandings(weekStart, standings, tableNames));
        sb.AppendLine();
        sb.AppendLine(MessageText.AllTimeStandings(
        [
            new AllTimeEntry(ids[0], 3, 21, 9, 6, 2, RankedStreak: 4, RegularStreak: 2),
            new AllTimeEntry(ids[1], 1, 18, 12, 0, 0, RankedStreak: -3),
            new AllTimeEntry(ids[2], 0, 4, 6, 9, 3, RegularStreak: 12),
            new AllTimeEntry(ids[3], 0, 0, 0, 1, 0),
        ], tableNames));
        sb.AppendLine();

        return sb.ToString();
    }

    /// <summary>Shows a direct message card; the link is drawn as the notifier adds it (the real URL needs the server id).</summary>
    private static void Card(StringBuilder sb, DirectMessage card, Func<string, string> show)
    {
        string body = show(card.Description) + (card.LinkedMessageId is null ? "" : $"\n[{card.LinkLabel}](link to message {card.LinkedMessageId})");
        sb.AppendLine($"│ **{card.Title}**   (color {card.ColorHex})");
        foreach (var line in body.Split('\n')) sb.AppendLine($"│ {line}");
        sb.AppendLine($"│ {card.Footer}");
        if (card.OptOutButton) sb.AppendLine($"│ [ {MessageText.OptOutButtonEmoji} {MessageText.OptOutButtonLabel} ]   (after pressing: footer \"{MessageText.OptedOutFooter}\" and [ {MessageText.OptInButtonEmoji} {MessageText.OptInButtonLabel} ])");
        sb.AppendLine();
    }

    private static void Section(StringBuilder sb, string title)
    {
        sb.AppendLine().AppendLine(); // extra space so the messages are easy to tell apart
        sb.AppendLine(title);
        sb.AppendLine(new string('─', Math.Min(title.Length, 72)));
    }

    /// <summary>Writes separate messages with a blank line between them, and one after the last.</summary>
    private static void Messages(StringBuilder sb, params string[] messages)
    {
        foreach (var message in messages) sb.AppendLine(message).AppendLine();
    }

    private static void Embed(StringBuilder sb, string? title, string description, string image, string footer, string? timestamp = null)
    {
        if (title is not null) sb.AppendLine($"│ **{title}**");
        foreach (var line in description.Split('\n')) sb.AppendLine($"│ {line}");
        sb.AppendLine($"│ [image: {image}]");
        sb.AppendLine($"│ {footer}{(timestamp is null ? "" : " · " + timestamp)}");
    }

    /// <summary>Resolves &lt;t:unix:style&gt; timestamps and &lt;@id&gt; mentions roughly as a Discord client shows them.</summary>
    internal static string Humanize(string text, TimeZoneInfo zone, DateTimeOffset now)
    {
        var playerNumbers = new Dictionary<string, int>();
        text = MentionPattern().Replace(text, m =>
        {
            if (!playerNumbers.TryGetValue(m.Groups[1].Value, out int n)) playerNumbers[m.Groups[1].Value] = n = playerNumbers.Count + 1;
            return $"@Player{n}";
        });

        return TimestampPattern().Replace(text, m =>
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            var local = TimeZoneInfo.ConvertTime(at, zone);
            return m.Groups[2].Value switch
            {
                "R" => Relative(at - now),
                "f" => local.ToString("d MMMM yyyy HH:mm", CultureInfo.InvariantCulture),
                _ => local.ToString("dddd d MMMM yyyy HH:mm", CultureInfo.InvariantCulture),
            };
        });
    }

    private static string Relative(TimeSpan d)
    {
        if (d < TimeSpan.Zero) return "just now";
        if (d.TotalHours >= 1) return $"in {Math.Round(d.TotalHours)} hours";
        return $"in {Math.Max(1, Math.Round(d.TotalMinutes))} minutes";
    }

    [GeneratedRegex(@"<@(\d+)>")]
    private static partial Regex MentionPattern();

    [GeneratedRegex(@"<t:(\d+):([a-zA-Z])>")]
    private static partial Regex TimestampPattern();
}
