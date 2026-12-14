using Discord;
using Discord.WebSocket;
using SkiaSharp;
using TurfGuess.Bot.Data;
using TurfGuess.Bot.Game;
using TurfGuess.Bot.Options;
using TurfGuess.Core.Grid;

namespace TurfGuess.Bot.Discord;

/// <summary>The Discord implementation of <see cref="IRoundChannel"/>.</summary>
public sealed class DiscordRoundChannel(DiscordSocketClient client, BotOptions options, SettingsRepository settings) : IRoundChannel
{
    /// <summary>How many recent messages recovery looks through for an already posted message.</summary>
    private const int RecoveryScanLimit = 50;

    public async Task<ulong?> FindRoundMessageAsync(RoundRecord round, CancellationToken ct)
    {
        string prefix = MessageText.ButtonIdPrefix(round.Id);
        foreach (var m in await RecentOwnMessagesAsync(round, ct))
            if (ButtonIds(m.Components).Any(id => id.StartsWith(prefix, StringComparison.Ordinal)))
                return m.Id;
        return null;
    }

    public async Task<ulong> PostRoundAsync(RoundRecord round, string imagePath, CancellationToken ct, ulong? replaceMessageId = null)
    {
        var channel = await ChannelAsync(round);
        string fileName = Path.GetFileName(imagePath);
        IReadOnlyList<Voter>? voters = options.Game.ShowVoteCount || round.ShowVotes ? [] : null;

        var embed = RoundEmbed(round, MessageText.RoundDescription(round, voters, closed: false, difficulty: options.Generator.Difficulty), fileName);

        if (replaceMessageId is { } replaceId && await channel.GetMessageAsync(replaceId, options: Request(ct)) is IUserMessage old)
        {
            // Write the new battle over the old message so repeated battles don't flood the channel.
            using var replacement = new FileAttachment(imagePath, fileName);
            await old.ModifyAsync(p =>
            {
                p.Embed = embed;
                p.Components = Buttons(round, disabled: false);
                p.Attachments = new[] { replacement };
            }, Request(ct));
            return old.Id;
        }

        using var file = new FileAttachment(imagePath, fileName);
        var message = await channel.SendFileAsync(file, embed: embed, components: Buttons(round, disabled: false),
            allowedMentions: AllowedMentions.None, options: Request(ct));
        return message.Id;
    }

    public async Task CloseRoundMessageAsync(RoundRecord round, IReadOnlyList<Voter>? voters, CancellationToken ct)
    {
        var message = await RoundMessageAsync(round, ct);
        if (message is null) return;
        await message.ModifyAsync(p =>
        {
            p.Components = Buttons(round, disabled: true);
            p.Embed = RoundEmbed(round, MessageText.RoundDescription(round, voters, closed: true, difficulty: options.Generator.Difficulty), AttachedFileName(message, round));
        }, Request(ct));
    }

    public async Task UpdateVotersAsync(RoundRecord round, IReadOnlyList<Voter> voters, CancellationToken ct)
    {
        var message = await RoundMessageAsync(round, ct);
        if (message is null) return;
        await message.ModifyAsync(
            p => p.Embed = RoundEmbed(round, MessageText.RoundDescription(round, voters, closed: false, difficulty: options.Generator.Difficulty), AttachedFileName(message, round)),
            Request(ct));
    }

    public async Task CancelRoundMessageAsync(RoundRecord round, CancellationToken ct)
    {
        var message = await RoundMessageAsync(round, ct);
        if (message is null) return;
        await message.ModifyAsync(p =>
        {
            p.Components = Buttons(round, disabled: true);
            p.Embed = RoundEmbed(round, MessageText.RoundCancelled, AttachedFileName(message, round));
        }, Request(ct));
    }

    public async Task<ulong?> FindRevealMessageAsync(RoundRecord round, CancellationToken ct)
    {
        string footer = MessageText.RevealFooter(round);
        if (round.Kind == RoundKind.Regular)
        {
            // A battle's reveal is written over its own message.
            var own = await RoundMessageAsync(round, ct);
            return own is not null && own.Embeds.Any(e => e.Footer?.Text == footer) ? own.Id : null;
        }
        foreach (var m in await RecentOwnMessagesAsync(round, ct))
            if (m.Embeds.Any(e => e.Footer?.Text == footer))
                return m.Id;
        return null;
    }

    public async Task<ulong> PostRevealAsync(RoundRecord round, RevealSummary summary, string imagePath, CancellationToken ct)
    {
        var channel = await ChannelAsync(round);
        string fileName = Path.GetFileName(imagePath);
        var winnerColor = SKColor.Parse(round.WinnerSide == Side.Left ? round.LeftColor : round.RightColor);

        var embed = new EmbedBuilder()
            .WithDescription(MessageText.Reveal(round, summary, options.Game.MaxListedWinners, difficulty: options.Generator.Difficulty))
            .WithColor(new Color(winnerColor.Red, winnerColor.Green, winnerColor.Blue))
            .WithImageUrl(MessageText.AttachmentUrl(fileName))
            .WithFooter(MessageText.RevealFooter(round))
            .Build();

        if (round.Kind == RoundKind.Regular && await RoundMessageAsync(round, ct) is { } battleMessage)
        {
            using var revealFile = new FileAttachment(imagePath, fileName);
            await battleMessage.ModifyAsync(p =>
            {
                p.Embed = embed;
                p.Components = new ComponentBuilder()
                    .WithButton(MessageText.BattleResetButtonLabel, MessageText.BattleResetButtonId(round.Id), ButtonStyle.Success,
                        emote: new Emoji(MessageText.BattleResetButtonEmoji))
                    .Build();
                p.Attachments = new[] { revealFile };
            }, Request(ct));
            return battleMessage.Id;
        }

        using var file = new FileAttachment(imagePath, fileName);
        // Mentions are disabled, so the correct guessers are named without being pinged.
        var message = await channel.SendFileAsync(file, embed: embed, allowedMentions: AllowedMentions.None, options: Request(ct));
        return message.Id;
    }

    public async Task ShowBattleRevealButtonAsync(ulong channelId, ulong messageId, RoundRecord runningBattle, CancellationToken ct)
    {
        var channel = await ChannelAsync(channelId);
        if (await channel.GetMessageAsync(messageId, options: Request(ct)) is not IUserMessage message) return;
        await message.ModifyAsync(p => p.Components = new ComponentBuilder()
            .WithButton(MessageText.BattleRevealButtonLabel, MessageText.BattleRevealButtonId(runningBattle.Id), ButtonStyle.Primary)
            .Build(), Request(ct));
    }

    public async Task<ulong> PostReminderAsync(RoundRecord round, int minutesLeft, int leftVotes, int rightVotes, (int Voters, int Correct)? previous, CancellationToken ct)
    {
        var channel = await ChannelAsync(round);
        string guild = channel is IGuildChannel g ? g.GuildId.ToString() : "@me";
        string url = $"https://discord.com/channels/{guild}/{round.ChannelId}/{round.MessageId}";
        var message = await channel.SendMessageAsync(MessageText.Reminder(round, minutesLeft, url, leftVotes, rightVotes, previous),
            allowedMentions: AllowedMentions.None, options: Request(ct));
        return message.Id;
    }

    public async Task<IReadOnlyDictionary<ulong, int>> CountReactionsAsync(IReadOnlyList<BotMessage> messages, CancellationToken ct)
    {
        var counts = new Dictionary<ulong, int>();
        foreach (var group in messages.GroupBy(m => m.ChannelId))
        {
            var channel = await ChannelAsync(group.Key);
            // Without this permission Discord can answer as if there is nothing there, so say what's wrong.
            if (channel is SocketGuildChannel guildChannel && !guildChannel.Guild.CurrentUser.GetPermissions(guildChannel).ReadMessageHistory)
                throw new InvalidOperationException($"The bot lacks Read Message History in channel {group.Key}.");

            foreach (var id in group.Select(m => m.MessageId))
            {
                if (await channel.GetMessageAsync(id, options: Request(ct)) is not IUserMessage message) continue;
                foreach (var (emote, reaction) in message.Reactions)
                {
                    var users = new HashSet<ulong>();
                    if (reaction.NormalCount > 0) await AddAsync(message, emote, reaction.NormalCount, ReactionType.Normal);
                    if (reaction.BurstCount > 0) await AddAsync(message, emote, reaction.BurstCount, ReactionType.Burst);
                    foreach (var user in users)
                        counts[user] = counts.GetValueOrDefault(user) + 1;

                    async Task AddAsync(IUserMessage m, IEmote e, int count, ReactionType type)
                    {
                        await foreach (var page in m.GetReactionUsersAsync(e, count, Request(ct), type))
                            users.UnionWith(page.Where(u => !u.IsBot).Select(u => u.Id));
                    }
                }
            }
        }
        return counts;
    }

    public async Task PostWeekSummaryAsync(string text, CancellationToken ct)
    {
        var channel = await ChannelAsync(settings.RankedChannelId());
        await channel.SendMessageAsync(text, allowedMentions: AllowedMentions.None, options: Request(ct));
    }

    // ---------------------------------------------------------------------------------------

    /// <summary>A round lives in the channel it was created for, so changing the ranked channel doesn't move an open round.</summary>
    private Task<IMessageChannel> ChannelAsync(RoundRecord round) => ChannelAsync((ulong)round.ChannelId);

    private async Task<IMessageChannel> ChannelAsync(ulong channelId)
    {
        if (client.GetChannel(channelId) is IMessageChannel cached) return cached;
        return await client.Rest.GetChannelAsync(channelId) as IMessageChannel
               ?? throw new InvalidOperationException($"Channel {channelId} not found, or it isn't a text channel.");
    }

    private async Task<IReadOnlyList<IMessage>> RecentOwnMessagesAsync(RoundRecord round, CancellationToken ct)
    {
        var channel = await ChannelAsync(round);
        var messages = await channel.GetMessagesAsync(RecoveryScanLimit, options: Request(ct)).FlattenAsync();
        return messages.Where(m => m.Author.Id == client.CurrentUser.Id && MessageText.IsFromThisRound(m.Timestamp, round)).ToList();
    }

    private async Task<IUserMessage?> RoundMessageAsync(RoundRecord round, CancellationToken ct)
    {
        if (round.MessageId is not { } id) return null;
        var channel = await ChannelAsync(round);
        return await channel.GetMessageAsync((ulong)id, options: Request(ct)) as IUserMessage;
    }

    /// <summary>Keeps the original embed (and its image) and swaps the description.</summary>
    /// <summary>
    /// The round embed, built the same way for the first post and for every edit. The image must
    /// always point at the message's own attachment (<c>attachment://file.png</c>): an edit that
    /// copies the existing embed gets the image back as a CDN link, and Discord then shows the
    /// now-unreferenced attachment a second time above the embed.
    /// </summary>
    private Embed RoundEmbed(RoundRecord round, string description, string fileName) => new EmbedBuilder()
        .WithTitle(MessageText.RoundTitle(round))
        .WithDescription(description)
        .WithImageUrl(MessageText.AttachmentUrl(fileName))
        .WithFooter(MessageText.RoundFooter(round, options.Game.ParsedTimeZone))
        .WithTimestamp(round.RevealAtTime) // shown in the footer in each viewer's own time zone
        .Build();

    /// <summary>The file name of the image attached to the round message (kept on edits).</summary>
    private static string AttachedFileName(IUserMessage message, RoundRecord round) =>
        message.Attachments.FirstOrDefault()?.Filename ?? Path.GetFileName(round.ImagePath);

    /// <summary>The two team buttons, plus Bet for ranked rounds (regular battles aren't scored, so there is nothing to bet on).</summary>
    private static MessageComponent Buttons(RoundRecord round, bool disabled)
    {
        var builder = new ComponentBuilder()
            .WithButton(round.LeftName, MessageText.ButtonId(round.Id, Side.Left), ButtonStyle.Secondary,
                emote: new Emoji(round.LeftEmoji), disabled: disabled)
            .WithButton(round.RightName, MessageText.ButtonId(round.Id, Side.Right), ButtonStyle.Secondary,
                emote: new Emoji(round.RightEmoji), disabled: disabled);
        if (round.Kind == RoundKind.Ranked)
            builder.WithButton(MessageText.BetButtonLabel, MessageText.BetButtonId(round.Id), ButtonStyle.Primary,
                emote: new Emoji(MessageText.BetButtonEmoji), disabled: disabled);
        else
            builder.WithButton(MessageText.BattleRevealButtonLabel, MessageText.BattleRevealButtonId(round.Id), ButtonStyle.Primary,
                disabled: disabled);
        builder.WithButton(MessageText.InfoButtonLabel, MessageText.InfoButtonId(round.Id), ButtonStyle.Secondary,
            emote: new Emoji(MessageText.InfoButtonEmoji), disabled: disabled);
        return builder.Build();
    }

    private static IEnumerable<string> ButtonIds(IEnumerable<IMessageComponent> components)
    {
        foreach (var c in components)
        {
            switch (c)
            {
                case ActionRowComponent row:
                    foreach (var id in ButtonIds(row.Components)) yield return id;
                    break;
                case ButtonComponent { CustomId: { } id }:
                    yield return id;
                    break;
            }
        }
    }

    private static RequestOptions Request(CancellationToken ct) => new() { CancelToken = ct };
}
