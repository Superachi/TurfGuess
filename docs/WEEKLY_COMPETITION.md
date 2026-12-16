# Weekly competition (design draft)

Status: implemented on this branch (not yet merged). Trophies are tallied but not displayed. Branch: `weekly-competition`.

## Rules

- A week runs Monday to Monday. The week boundary uses a time zone set in config (e.g. `Game:TimeZone`).
- Each round has a rank, C to X, worth 1 to 5 points (`Points = (int)rank + 1`).
- Every player who votes is **participating**. Nothing is ever lost without a bet.
- Each voter can toggle a **🎲 Bet** on the round at any time until the reveal. It only counts if they voted.

| Outcome        | No bet  | Bet         |
|----------------|---------|-------------|
| Correct guess  | +points | +2 × points |
| Wrong guess    | 0 (~)   | −points     |

- A player's weekly score never goes below 0. A loss is capped at the current score.
- A **win** is a correct guess. Wins are tallied per player per week.
- Weekly winner: highest points. Tie: most wins. Still tied: everyone tied is a winner.
- A **streak** is the number of correct (`3🔥`) or wrong (`3🧊`) guesses in a row; a guess with the other outcome starts a new streak. Rounds a player skips don't change it, and it carries over between weeks. Ranked and regular battles have separate streaks. A streak is shown from 2 up. It is worked out from the stored votes and round winners, not kept as a separate counter.
- Trophies (weeks won) are tallied and stored, but **not displayed yet**.

## Highlights

The weekly summary also shows up to three awards, drawn at random from those that have a winner that week. Only ranked rounds count, and only players who voted that week can win one.

| Award | Goes to the player who… | Reason in the post |
|---|---|---|
| Speedster | voted fastest on average (first vote, from when the round was posted), and voted all 7 days | fastest to vote |
| Thinker | voted slowest on average, and voted all 7 days | took the most time |
| Calculated Gambler | bet the fewest times, of those who voted on at least 4 days; automatic bets count | bet the least |
| Strategist | used ℹ️ on the most rounds | checked ℹ️ the most |
| Analyst | switched team, or pressed 🎲 after voting, the most | changed their mind the most |
| Risk Taker | lost the most points on bets | lost the most on bets |
| Sniper | ended the week on the longest win streak (2 or more), counting only this week's rounds | longest win streak this week |
| Expressive | put the most reactions on the bot's round, reminder and reveal messages | reacted the most |

- Speedster and Thinker need at least two players who voted all 7 days (Monday to Sunday).
- Two tied players share an award. With three or more tied it isn't drawn; Calculated Gambler isn't drawn on any tie.
- Each emoji on each message counts once. The week's last reveal is posted seconds before the summary, so reactions on it count for the next week.
- The draw follows from the week, so a retried summary shows the same awards. When reactions can't be read, only Expressive is left out; the summary is never held back for the awards.

## Messages

### Round message (voting open)

```
Which team do you think painted more? Cast your vote!

**Rank A**
Worth 3 points · bet: win +6 / lose −3
Results in 2 hours (Fri 18:00).

3 players have voted: 🎲@Ann, @Bo, 🎲@Cy
```

A 🎲 before a name means that player is betting. Only who voted and who bets is shown, never the side.
Buttons: the two team votes plus a 🎲 Bet toggle.

### Reveal

```
## 🔴 Red wins!
🔴 51.0% · 🔵 46.0% · (3% unpainted)

Victory (🔴4)
🏆🎲@Ann · 14p [+6] · 3🔥
🎲@Dee · 11p [+6]
@Bo · 9p [+3]
@Eli · 3p [+3]

Defeat (🔵2)
🎲@Cy · 2p [−3]
@SafePlayer · 0p [±0]
```

- Each voter has a line: points this week, this round's change, and the streak from 2 up. Most points first.
- 🏆 marks the week's leader. There is no separate standings block; `/turf standings` has the table.
- Edge cases: no winners, no losers, nobody voted. The Defeat list is left out when empty.
- Both lists are cut off at the existing `maxListed` and message limit ("…and N more").
- A bet loss that hits the floor shows the capped amount, e.g. `🎲@Cy · 0p [−1]` when only 1 point was left.

### Weekly rollover (Sunday)

Posted right **after** the last reveal of a week (day 7/7, the Sunday reveal), before the next round opens. "Last" means the next round would count for a later week, so an early `/turf-admin reveal-now` on Sunday doesn't close the week too soon. If posting fails, it is retried at the next reveal, before that reveal is posted.

```
🏁 Week 46 is over!
🏆 @Ann wins with 41 pts and 17 wins.

✨ Highlights
🥇 Speedster @Bo · fastest to vote
🥇 Sniper @Ann and @Cy · longest win streak this week

📊 Final standings
  #  Player   Pts  Wins
* 1  Ann       41    17
  2  Bo        33    14
-# * week winner · A new week starts now.
```

The table lists every player who scored that week. Ties name every tied winner.

## Open for implementation

- Storage: per-round `bet` flag on votes, per-round points delta, per-week totals, a trophy tally.
- The full table is in `/turf standings`.
- A bet loss at the floor shows the capped amount, e.g. `[−1]`; a player already at 0 shows `[±0]`.
