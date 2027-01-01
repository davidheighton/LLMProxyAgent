using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace MTC;

internal sealed partial class MtcGameCommandSender
{
    // ---------------------------------------------------------------------------------------------------------------
    // Planet operations: a small dialog engine answers only prompts it recognizes and stops (sending nothing) at any
    // other, so an unexpected server question is reported instead of guessed at.
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly TimeSpan PlanetDialogTimeout = TimeSpan.FromSeconds(90);

    /// <summary>A step response meaning "seen; send nothing and keep waiting".</summary>
    private const string PlanetDialogSkip = "\u0000skip";

    /// <summary>
    /// Prefix for a reply sent as a single key without the rule's Enter: a hotkey prompt takes the key at once and the
    /// Enter would answer the next question (observed 2026-11-29: "Beam to what sector? (U=Upgrade Q=Quit)" took U, and
    /// the Enter answered "Do you want to upgrade this transporter? (Y/N)" with its default, No).
    /// </summary>
    private const string PlanetDialogKeyOnly = "\u0000key:";

    private static readonly PlanetDialogStep StrayQuitGuard =
        new(new Regex(@"^\s*Confirmed\? \(Y/N\)", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 3);

    private sealed record PlanetDialogStep(
        Regex Prompt,
        Func<Match, int, string?> Respond,
        bool AppendEnter = false,
        int MaxUses = 1,
        bool FromServerLine = false,
        // Answered only if nothing newer asks for input after a moment: the line may be a leftover redisplay.
        bool SettleFirst = false);

    private sealed class PlanetDialogResult(IReadOnlyList<MtcServerPrompt> lines, MtcServerPrompt finalPrompt)
    {
        public IReadOnlyList<MtcServerPrompt> Lines { get; } = lines;
        public MtcServerPrompt FinalPrompt { get; } = finalPrompt;
    }

    /// <summary>A prompt waiting for input ends with ?, :, ], or ); an echoed answer or a partial line does not.</summary>
    private static bool IsAwaitingInput(string text)
    {
        string trimmed = text.TrimEnd();
        return trimmed.Length > 0 &&
               (trimmed[^1] is '?' or ':' or ']' or ')' || LLMSurvivingProxyAgent.Runtime.CorpPlaystyle.IsQuotedQuestion(trimmed)) &&
               // A plotted course ("503 > (2321) > (2291)") ends in ')' but asks nothing.
               !CoursePathLine.IsMatch(trimmed);
    }

    private static readonly Regex CoursePathLine =
        new(@"^\s*\(?\d+\)?(?:\s*>\s*\(?\d+\)?)+$", RegexOptions.Compiled);

    /// <summary>
    /// True when the game printed something of its own between the answer and the prompt: neither another copy of the
    /// answered prompt (its echo included) nor a fighter report.
    /// </summary>
    private bool GameRepliedBetween(string answered, DateTimeOffset answeredAt, DateTimeOffset promptAt) =>
        (getRecentServerLines?.Invoke() ?? []).Any(line =>
            line.Timestamp > answeredAt && line.Timestamp < promptAt &&
            line.Text.Trim() is { Length: > 0 } text &&
            !text.StartsWith(answered, StringComparison.OrdinalIgnoreCase) &&
            !answered.StartsWith(text, StringComparison.OrdinalIgnoreCase) &&
            !LLMSurvivingProxyAgent.Core.ServerDataLines.IsFighterReport(text));

    /// <summary>
    /// The same prompt printed again after a broadcast (a corp fighter report reprints "&lt;StarDock&gt; Where to?" or
    /// "Planet command" every half second when rival ships stream past the corp's toll fighters), or a fragment of it.
    /// Counting those as newer questions left StarDock and planet dialogs waiting until their deadline, every time
    /// (corp-b, 2026-12-21: the Federal Commission application and every planet landing under the flood).
    /// </summary>
    private static bool IsSamePromptReprinted(MtcServerPrompt candidate, MtcServerPrompt prompt)
    {
        string newer = candidate.Text.Trim();
        string older = prompt.Text.Trim();
        return newer.Length > 0 && (newer.Equals(older, StringComparison.OrdinalIgnoreCase) ||
                                    older.StartsWith(newer, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<PlanetDialogResult> RunPlanetDialogAsync(
        string description,
        string initialKeys,
        bool initialEnter,
        IReadOnlyList<PlanetDialogStep> steps,
        Func<MtcServerPrompt, bool> isFinished,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        bool settledLinesAsk = false)
    {
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException($"{description} requires MTC action approval.");
        }

        Interlocked.Increment(ref _dialogsUnderWay);
        using IDisposable underWay = new ActionDisposable(() => Interlocked.Decrement(ref _dialogsUnderWay));

        // A prompt the game prints twice (a wormhole or radio message mid-dialog) can make a "Q" meant for a sub-menu reach the
        // main Command prompt, which quits the game: "<Quit>" then "Confirmed? (Y/N)?" (observed 2026-11-27: the capture
        // pilot sat at that question after setting an avoided sector). Every dialog declines it first.
        // Last, so a dialog's own [Pause] step wins: any other pause is continued. This server pauses after the StarDock
        // landing art, which left all six members of a new corp parked there (2026-12-17).
        steps = [StrayQuitGuard, .. steps, new(new Regex(@"^\s*\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 40)];
        await WaitForDisplayAnswerAsync(cancellationToken).ConfigureAwait(false);
        // One place for every sale, purchase and theft at a port: corp-e's 02 docked at its home port for Fuel Ore and was busted for a theft of
        // an hour before, 732 experience (2026-12-28 18:58).
        if (GetRecentPromptObservations().LastOrDefault(candidate => !candidate.IsPresenceHeartbeat) is { } here &&
            BustedPortMarks.RefusesDocking(initialKeys, here.Text, _bustedPorts))
        {
            TWXProxy.Core.GlobalModules.DebugLog($"[Busted] {description}: not docking at a port that busted this trader.\n");
            return new PlanetDialogResult([], here);
        }
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult first = await submitCommand(initialKeys, initialEnter)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!first.Success)
        {
            throw new InvalidOperationException($"MTC rejected the {description} input: {first.Message}");
        }

        var uses = new int[steps.Count];
        DateTimeOffset lastHandled = startedAt;
        bool anyStepAnswered = false;
        int staleCommandSkips = 0;
        int cutShortWaits = 0;
        int autopilotDeclines = 0;
        int dataLineSkips = 0;
        string? lastAnsweredText = null;
        DateTimeOffset lastAnsweredAt = DateTimeOffset.MinValue;
        DateTimeOffset deadline = startedAt + (timeout ?? PlanetDialogTimeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Some questions arrive as plain lines followed by an input box ("What do you want to name this
            // planet? (Class M, Earth Type)" then "[-----]"); steps marked FromServerLine answer those too.
            MtcServerPrompt? prompt = GetRecentPromptObservations()
                .Where(candidate =>
                    !candidate.IsPresenceHeartbeat &&
                    candidate.Timestamp > lastHandled &&
                    (IsAwaitingInput(candidate.Text) ||
                     // Questions without "?" or ":" ("Enter Corp name") arrive as prompts too.
                     steps.Where((step, index) => step.FromServerLine && uses[index] < step.MaxUses)
                         .Any(step => step.Prompt.IsMatch(candidate.Text))))
                .Concat((getRecentServerLines?.Invoke() ?? [])
                    .Where(line =>
                        line.Timestamp > lastHandled &&
                        steps.Where((step, index) => step.FromServerLine && uses[index] < step.MaxUses)
                            .Any(step => step.Prompt.IsMatch(line.Text))))
                .OrderBy(candidate => candidate.Timestamp)
                .FirstOrDefault();
            if (prompt is null && settledLinesAsk &&
                GetRecentPromptObservations().LastOrDefault(candidate => !candidate.IsPresenceHeartbeat) is { } newest && newest.Timestamp > lastHandled &&
                LLMSurvivingProxyAgent.Core.KeyTiming.IsSettledQuestion(newest.Text, lastAnsweredText, DateTimeOffset.UtcNow - newest.Timestamp,
                    (getRecentServerLines?.Invoke() ?? []).Any(line => line.Timestamp > newest.Timestamp)))
            {
                prompt = newest;
            }
            if (prompt is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
                continue;
            }

            lastHandled = prompt.Timestamp;
            if (lastAnsweredText is not null &&
                // The same prompt, or its full line after the fragment just answered ("What Class of port do you want to
                // build?" then "... (1-8, H for Help, Q to Quit) [?]", corp-b's CEO 2026-12-21: the second copy got Q).
                // Either way round: the bank menu alternated "(?) ?" and "(?)" copies (corp-b 03, 2026-12-21 21:04).
                (prompt.Text.Trim().StartsWith(lastAnsweredText, StringComparison.OrdinalIgnoreCase) ||
                 lastAnsweredText.StartsWith(prompt.Text.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                prompt.Timestamp - lastAnsweredAt < TimeSpan.FromMilliseconds(120) &&
                // ...unless the game's reply came first: on the LAN it answers in under 120 ms ("This Citadel does not have a
                // Planetary Shielding System." then the menu 78 ms after G, corp-a's CEO 2026-12-22 06:26; the menu was
                // skipped and the dialog sat 90 s). Fighter reports are not a reply: they were what reprinted the bank menu.
                !GameRepliedBetween(lastAnsweredText, lastAnsweredAt, prompt.Timestamp))
            {
                // The same prompt observed again within a few milliseconds of answering it: the game cannot have replied
                // yet. The bank menu arrived five times in 3 ms; D went to the first and Q to the rest, which landed in the
                // deposit question and left it open for an hour (corp-b 02 and 03, 2026-12-21).
                continue;
            }
            if (!anyStepAnswered && IsMainCommandPromptText(prompt) && prompt.Timestamp - startedAt < TimeSpan.FromMilliseconds(120) &&
                // ...unless the game answered first: on the LAN a lift-off's Q gets "Blasting off from Farm 1" and the Command
                // prompt within 64 ms, which was skipped, so every planet trade's leave waited out the 90 s timeout (both CEOs,
                // 2026-12-22 10:25-10:39, "RunPlanetTrade took 93s" each cycle).
                !GameRepliedBetween(prompt.Text.Trim(), startedAt, prompt.Timestamp))
            {
                // Too soon to answer this dialog's keys (replies take ~150 ms): left over from the previous command.
                continue;
            }
            if (isFinished(prompt))
            {
                // A "Planet command" line finishes only if nothing newer asks for input after a moment: fighter reports
                // redisplay it ahead of the dialog's question, which was then left open (2026-12-12, four dialogs).
                // So does the main Command prompt before any question was answered: a chat message just sent ends with one, which was taken for
                // the end of a tow, and "Do you wish to tow a manned ship?" stayed open (corp-d's CEO, 2026-12-27 10:23:49).
                if (PlanetCommandPrompt.IsMatch(prompt.Text) || !anyStepAnswered && IsMainCommandPromptText(prompt))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(600), cancellationToken).ConfigureAwait(false);
                    if (GetRecentPromptObservations().Any(candidate =>
                            !candidate.IsPresenceHeartbeat && candidate.Timestamp > prompt.Timestamp && IsAwaitingInput(candidate.Text) &&
                            !ServerDataLines.MistakenForPrompt(candidate.Text) && !IsSamePromptReprinted(candidate, prompt)))
                    {
                        continue;
                    }
                }

                // Server lines can reach the event list a moment after the prompt that ends the dialog.
                await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken).ConfigureAwait(false);
                IReadOnlyList<MtcServerPrompt> lines = (getRecentServerLines?.Invoke() ?? [])
                    .Where(line => line.Timestamp >= startedAt)
                    .ToArray();
                return new PlanetDialogResult(lines, prompt);
            }

            bool answered = false;
            for (int index = 0; index < steps.Count && !answered; index++)
            {
                PlanetDialogStep step = steps[index];
                Match match = step.Prompt.Match(prompt.Text);
                if (!match.Success || uses[index] >= step.MaxUses)
                {
                    continue;
                }

                if (step.SettleFirst)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(600), cancellationToken).ConfigureAwait(false);
                    if (GetRecentPromptObservations().Any(candidate =>
                            !candidate.IsPresenceHeartbeat && candidate.Timestamp > prompt.Timestamp && IsAwaitingInput(candidate.Text) &&
                            !IsSamePromptReprinted(candidate, prompt)))
                    {
                        answered = true; // the newer prompt is handled next
                        break;
                    }
                }

                string? response = step.Respond(match, uses[index]);
                if (response is null)
                {
                    continue;
                }
                if (response == PlanetDialogSkip)
                {
                    uses[index]++;
                    answered = true;
                    break;
                }

                uses[index]++;
                bool appendEnter = step.AppendEnter;
                if (response.StartsWith(PlanetDialogKeyOnly, StringComparison.Ordinal))
                {
                    response = response[PlanetDialogKeyOnly.Length..];
                    appendEnter = false;
                }
                TWXProxy.Core.GlobalModules.DebugLog(
                    $"[Planet] {description}: '{Shorten(prompt.Text)}' -> '{response}'{(appendEnter ? " + Enter" : string.Empty)}.\n");
                // Bounded: the dialog's own deadline is only read between replies, so a send that never returned held the
                // member for good (05 after "Ship transport" -> Q, 2026-12-12 21:15).
                MtcRpcActionResult reply = await submitCommand(response, appendEnter)
                    .WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                    .ConfigureAwait(false);
                if (!reply.Success)
                {
                    throw new InvalidOperationException($"MTC rejected a {description} reply: {reply.Message}");
                }

                lastAnsweredText = prompt.Text.Trim();
                // When the reply went out, not when the prompt was seen: copies already queued when the dialog was behind
                // were printed seconds apart by fighter reports, outside a window measured from the prompt (corp-b 02's
                // bank visit at 2026-12-22 00:35 still got D then Q, Q, Q).
                lastAnsweredAt = DateTimeOffset.UtcNow;
                answered = true;
            }

            if (!answered && !anyStepAnswered && staleCommandSkips < 8 && IsMainCommandPromptText(prompt))
            {
                // A Command prompt from the move that just finished, seen before this dialog's first question.
                staleCommandSkips++;
                continue;
            }
            // Only the whole question: "... [N]" came 30 ms ahead of its " ? ", got this Y, and the toll step's N then opened the NavPoint menu;
            // corp-d's colonizer walked for 20 minutes after it (2026-12-27 20:23:34).
            if (!answered && KeyTiming.AsksToStopHere(prompt.Text) && autopilotDeclines < 3)
            {
                // An express move still under way from before this dialog: stop here (as plain movement does).
                autopilotDeclines++;
                TWXProxy.Core.GlobalModules.DebugLog($"[Planet] {description}: stopping a stray express move.\n");
                MtcRpcActionResult stopped = await submitCommand("Y", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!stopped.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the stop-in-sector answer: {stopped.Message}");
                }
                continue;
            }
            if (!answered && prompt.Text.Contains("Engage the Autopilot", StringComparison.OrdinalIgnoreCase) && autopilotDeclines < 2)
            {
                // A stray autopilot offer left by an earlier move command: decline it and carry on.
                autopilotDeclines++;
                TWXProxy.Core.GlobalModules.DebugLog($"[Planet] {description}: declining a stray autopilot prompt.\n");
                MtcRpcActionResult declined = await submitCommand("N", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!declined.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the autopilot decline: {declined.Message}");
                }
                continue;
            }
            if (!answered && Regex.IsMatch(prompt.Text, @"engage the TransWarp drive\s*\?", RegexOptions.IgnoreCase) && autopilotDeclines < 3)
            {
                // A TransWarp offer from a move still settling when this dialog began: decline it and carry on (corp-a's CEO
                // lost ten fuel-depot steps to it, 2026-12-20/21).
                autopilotDeclines++;
                TWXProxy.Core.GlobalModules.DebugLog($"[Planet] {description}: declining a stray TransWarp prompt.\n");
                MtcRpcActionResult declinedWarp = await submitCommand("N", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!declinedWarp.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the TransWarp decline: {declinedWarp.Message}");
                }
                continue;
            }
            if (!answered && dataLineSkips < 200 && LLMSurvivingProxyAgent.Core.ServerDataLines.MistakenForPrompt(prompt.Text))
            {
                // A display line caught unterminated, or a fighter report mid-dialog: its full text still reaches the
                // server lines (observed 2026-11-30: 17 holo scans failed on "Traders : Captain VORTEXCLIMB [1]", and a
                // Farm 22199-2 landing on "Deployed Fighters Report Sector 19848:").
                dataLineSkips++;
                continue;
            }
            anyStepAnswered |= answered;
            if (!answered && IsMainCommandPromptText(prompt))
            {
                // A fighter report redisplays the Command line while an answer is still being processed: "Land on which planet"
                // -> 9, the line 0.2 s later, then the landing (2026-12-12 19:55 and 19:59). Fail only if nothing else follows.
                await Task.Delay(TimeSpan.FromMilliseconds(900), cancellationToken).ConfigureAwait(false);
                if (GetRecentPromptObservations().Any(candidate =>
                        !candidate.IsPresenceHeartbeat && candidate.Timestamp > prompt.Timestamp && IsAwaitingInput(candidate.Text)))
                {
                    continue;
                }
            }
            if (!answered && cutShortWaits < 12 && LLMSurvivingProxyAgent.Core.KeyTiming.IsRadioMessageUnderWay(prompt.Text))
            {
                cutShortWaits++;
                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (!answered && cutShortWaits < 12)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken).ConfigureAwait(false);
                if (LLMSurvivingProxyAgent.Core.KeyTiming.WasCutShort(prompt.Text, GetRecentPromptObservations()
                        .Where(candidate => !candidate.IsPresenceHeartbeat && candidate.Timestamp > prompt.Timestamp)
                        .Select(candidate => candidate.Text)) ||
                    LLMSurvivingProxyAgent.Core.KeyTiming.BecameALine(prompt.Text, (getRecentServerLines?.Invoke() ?? [])
                        .Where(line => line.Timestamp >= prompt.Timestamp)
                        .Select(line => line.Text)))
                {
                    cutShortWaits++;
                    continue;
                }
            }
            if (!answered)
            {
                // Never leave the session parked in a submenu: when the prompt offers a quit key, back out first.
                bool backedOut = false;
                if (LLMSurvivingProxyAgent.Core.StalledPrompts.OffersQuit(prompt.Text))
                {
                    // A typed-number prompt ("Land on which planet <Q to abort> ?") needs Enter after the Q: without it the Q sat in the
                    // input line and every later cycle added another (01, 2026-12-08: "? QQQQ").
                    bool typedPrompt = LLMSurvivingProxyAgent.Core.StalledPrompts.NeedsEnter(prompt.Text);
                    MtcRpcActionResult quit = await submitCommand("Q", typedPrompt)
                        .WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                    backedOut = quit.Success;
                }
                TWXProxy.Core.GlobalModules.DebugLog(
                    $"[Planet] {description}: unrecognized prompt '{Shorten(prompt.Text)}'; {(backedOut ? "backed out with Q" : "nothing sent")}.\n");
                // What the game said is the only way to tell why (Farm 2 "Land on which planet" -> 9 -> Command prompt, 2026-12-12).
                TWXProxy.Core.GlobalModules.DebugLog($"[Planet] {description}: the game's last lines: {string.Join(
                    " / ", (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= startedAt)
                        .Select(line => line.Text.Trim()).Where(text => text.Length > 0).TakeLast(14))}\n");
                throw new InvalidDataException(
                    $"{description} stopped at an unrecognized prompt: '{Shorten(prompt.Text)}'. " +
                    (backedOut ? "Backed out with Q." : "No response was sent."));
            }
        }

        throw new TimeoutException($"{description} did not finish within {(timeout ?? PlanetDialogTimeout).TotalSeconds:N0} seconds.");

        static string Shorten(string text) => text.Length <= 120 ? text.Trim() : text.Trim()[..120];
    }

    private static bool IsCommandPromptText(MtcServerPrompt prompt) =>
        TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string surface) &&
        string.Equals(surface, "Command", StringComparison.OrdinalIgnoreCase);

    /// <summary>The main Command prompt only: "Corporate command [TL=" and "Computer command [TL=" look alike.</summary>
    private static bool IsMainCommandPromptText(MtcServerPrompt prompt) =>
        IsCommandPromptText(prompt) && !SubMenuCommandPrompt.IsMatch(prompt.Text);

    private static readonly Regex SubMenuCommandPrompt =
        new(@"(?:Corporate|Computer|Planet|Citadel)\s+command", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanetCommandPrompt =
        new(@"Planet command \(\?=help\)(?: \[[A-Z]\])?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // The prompt is often not verified for a few seconds after a jump or a sector display on this server (corp-b, 2026-12-20: every treasury
    // landing right after arriving failed at once with 135,000,000 credits aboard): wait for it before giving up.
    private async Task EnsureAtCommandPromptForAsync(string description, CancellationToken cancellationToken)
    {
        for (int waited = 0; waited < 180 && !isAtCommandPrompt(); waited++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
        EnsureAtCommandPromptFor(description);
    }

    /// <summary>As below, after giving a display still being printed a moment to end.</summary>
    private async Task EnsureAtCommandPromptSoonAsync(string description, CancellationToken cancellationToken)
    {
        DateTimeOffset until = DateTimeOffset.UtcNow.AddSeconds(1.5);
        while (!isAtCommandPrompt() && DateTimeOffset.UtcNow < until)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
        }
        EnsureAtCommandPromptFor(description);
    }

    /// <summary>Fighters placed in Federation space are destroyed, with a tenth of the ship's own and of its holds.</summary>
    private void EnsureFightersAllowedHere()
    {
        if (ServerDataLines.FederationSpace(LatestCommandSector(), (getRecentServerLines?.Invoke() ?? []).Select(line => line.Text)))
        {
            throw new InvalidOperationException("No fighters are moved in Federation space: the game destroys them.");
        }
    }

    private void EnsureAtCommandPromptFor(string description)
    {
        if (!isAtCommandPrompt())
        {
            throw new InvalidOperationException($"{description} requires a verified Command prompt.");
        }
    }

    // Quick stats ("GTorp 10", "AtmDt 5") or the I display ("Genesis Torps  : 10", "Atomic Detn.   : 5").
    private static readonly Regex QuickStatsGenesisCount =
        new(@"(?:GTorp|Genesis Torps\s*:)\s+(?<n>[\d,]+)", RegexOptions.Compiled);
    private static readonly Regex QuickStatsDetonatorCount =
        new(@"(?:AtmDt|Atomic Detn\.\s*:)\s+(?<n>[\d,]+)", RegexOptions.Compiled);
    private static readonly Regex QuickStatsColonistCount = new(@"(?:^|\W)Col\s+(?<n>[\d,]+)", RegexOptions.Compiled);

    public async Task<IReadOnlyList<string>> ProbeStarDockAreaAsync(
        string agentId,
        char areaKey,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (!char.IsAsciiLetter(areaKey))
        {
            throw new ArgumentOutOfRangeException(nameof(areaKey));
        }

        EnsureAtCommandPromptFor("A StarDock area probe");
        bool areaOpened = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"StarDock area {areaKey} probe",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S"),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase),
                    (_, use) =>
                    {
                        if (use == 0)
                        {
                            areaOpened = true;
                            return areaKey.ToString();
                        }
                        return "Q";
                    },
                    MaxUses: 2, SettleFirst: true),
                // Inside the area: list its options once with "?", then leave without choosing anything.
                new(new Regex(@".", RegexOptions.Singleline),
                    (_, use) => !areaOpened ? null : use == 0 ? "?" : "Q",
                    MaxUses: 4)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<string>> ProbeShipyardOptionsAsync(
        string agentId,
        string optionKeys,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (string.IsNullOrEmpty(optionKeys) || !optionKeys.All(char.IsAsciiLetter))
        {
            throw new ArgumentOutOfRangeException(nameof(optionKeys));
        }
        EnsureAtCommandPromptFor("A shipyard probe");
        int nextOption = 0;
        bool inShipyards = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Shipyard options probe",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S", MaxUses: 1),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase), (_, use) =>
                {
                    if (use == 0)
                    {
                        inShipyards = true;
                        return "S";
                    }
                    return "Q";
                }, MaxUses: 2, SettleFirst: true),
                // At the Shipyards prompt: open the next option, or leave once every option has been seen.
                new(new Regex(@"<Shipyards> Your option", RegexOptions.IgnoreCase), (_, _) =>
                    nextOption < optionKeys.Length ? optionKeys[nextOption++].ToString() : "Q", MaxUses: optionKeys.Length + 2),
                // Inside an option: never confirm anything.
                new(new Regex(@"\(Y/N\)|\[Y/N\]", RegexOptions.IgnoreCase), (_, _) => inShipyards ? "N" : null, MaxUses: 6),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 6),
                new(new Regex(@"\?\s*$|:\s*$", RegexOptions.IgnoreCase), (_, _) => inShipyards ? "Q" : null, AppendEnter: true, MaxUses: 8)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    private static readonly Regex SectorDisplayHeader = new(@"^\s*Sector\s*:\s*(?<sector>\d+)\b", RegexOptions.Compiled);

    private static readonly Regex LandingListRow = new(
        @"^\s*<\s*\d+\s*>\s+(?<name>.+?)\s{2,}(?:Level\s+(?<level>\d+)|None)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LandedPlanetSector = new(@"^\s*Planet #\d+ in sector (?<sector>\d+)", RegexOptions.Compiled);

    /// <summary>
    /// Reads the latest landing list ("Registry# and Planet Name ... Citadel RLvl") printed at a Command prompt in
    /// <paramref name="sector"/>: its rows with "Level N" in the Citadel column. Corp-a's treasury role went to a "Farm 1"
    /// without a citadel while its level 3 citadel stood on "Meridian 03-1424-14" (2026-12-22).
    /// </summary>
    public IReadOnlyList<(string Name, int Level)> GetCitadelPlanetsFromLandingList(string agentId, int sector)
    {
        ValidateAgentId(agentId);
        MtcServerPrompt[] lines = (getRecentServerLines?.Invoke() ?? []).ToArray();
        for (int index = lines.Length - 1; index >= 0; index--)
        {
            if (!lines[index].Text.Contains("Registry# and Planet Name", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            // The landing that follows names the sector ("Planet #99 in sector 25959: Farm 1"); a list from another sector is
            // not this one's. The Command prompt before the list is a prompt, not a server line, so it cannot tell.
            for (int next = index + 1; next < lines.Length && next <= index + 80; next++)
            {
                Match landed = LandedPlanetSector.Match(lines[next].Text);
                if (landed.Success)
                {
                    if (int.Parse(landed.Groups["sector"].Value, CultureInfo.InvariantCulture) != sector)
                    {
                        return [];
                    }
                    break;
                }
            }
            var citadels = new List<(string Name, int Level)>();
            for (int next = index + 1; next < lines.Length && next <= index + 60; next++)
            {
                string text = lines[next].Text;
                if (text.Contains("Land on which planet", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                Match row = LandingListRow.Match(text);
                if (row.Success && row.Groups["level"].Success)
                {
                    citadels.Add((row.Groups["name"].Value.Trim(), int.Parse(row.Groups["level"].Value, CultureInfo.InvariantCulture)));
                }
            }
            return citadels.OrderByDescending(citadel => citadel.Level).ToArray();
        }
        return [];
    }

    public IReadOnlyList<string> GetPlanetsInCurrentSector(string agentId, int sector)
    {
        ValidateAgentId(agentId);
        MtcServerPrompt[] lines = (getRecentServerLines?.Invoke() ?? []).ToArray();
        for (int index = lines.Length - 1; index >= 0; index--)
        {
            Match header = SectorDisplayHeader.Match(lines[index].Text);
            if (!header.Success)
            {
                continue;
            }
            if (int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture) != sector)
            {
                return [];
            }

            var planets = new List<string>();
            bool inPlanets = false;
            for (int next = index + 1; next < lines.Length && next <= index + 15; next++)
            {
                string text = lines[next].Text;
                if (text.StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                if (text.TrimStart().StartsWith("Planets", StringComparison.OrdinalIgnoreCase))
                {
                    inPlanets = true;
                }
                else if (!text.StartsWith(' '))
                {
                    inPlanets = false;
                }
                if (inPlanets && SectorPlanetLine.Parse(text) is { } planet)
                {
                    planets.Add(planet.Name);
                }
            }

            return planets;
        }

        return [];
    }

    public async Task<IReadOnlyList<string>> UseGalacticBankAsync(
        string agentId,
        string command,
        long? amount,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (string.IsNullOrWhiteSpace(command) || command.Length > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(command));
        }

        EnsureAtCommandPromptFor("Visiting the Galactic Bank");
        bool commandSent = false;
        bool amountSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Galactic Bank",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S"),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase),
                    (_, use) => use == 0 ? "G" : "Q",
                    MaxUses: 2, SettleFirst: true),
                new(new Regex(@"<Galactic Bank>", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        if (!commandSent)
                        {
                            commandSent = true;
                            return command;
                        }
                        return "Q";
                    },
                    MaxUses: 4),
                new(new Regex(@"(?:How much|how many credits|amount)[^(]*(?:\((?<max>[\d,]+)\))?", RegexOptions.IgnoreCase), (match, _) =>
                {
                    if (amount is not { } value || amountSent)
                    {
                        return "0";
                    }
                    amountSent = true;
                    // The question offers the most it accepts ("deposit? (275,532)": room left under the 500,000
                    // account cap, or the balance on a withdrawal); asking for more is refused outright.
                    if (match.Groups["max"].Success &&
                        long.TryParse(match.Groups["max"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                            NumberStyles.None, CultureInfo.InvariantCulture, out long cap))
                    {
                        value = Math.Min(value, cap);
                    }
                    return value.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: 2),
                new(new Regex(@"\(Y/N\)|\[Y/N\]", RegexOptions.IgnoreCase), (_, _) => amountSent ? "Y" : "N", MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Bank] {command} {amount}: {string.Join(" / ", lines.TakeLast(30))}\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> ApplyForFederalCommissionAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Applying for a Federal Commission");
        bool applied = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Federal Commission application",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S"),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase),
                    (_, use) => use == 0 ? "P" : "Q",
                    MaxUses: 2, SettleFirst: true),
                new(new Regex(@"<FedPolice>", RegexOptions.IgnoreCase),
                    (_, use) =>
                    {
                        if (use == 0)
                        {
                            applied = true;
                            return "A";
                        }
                        return "Q";
                    },
                    MaxUses: 2),
                new(new Regex(@"\(Y/N\)|\[Y/N\]", RegexOptions.IgnoreCase), (_, _) => applied ? "Y" : null, MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    private static readonly Regex ShipListEntry =
        new(@"<(?<letter>[A-Z])>\s+(?<name>.+?)\s{2,}(?<price>[\d,]+)?\s*$", RegexOptions.Compiled);
    private static readonly Regex NumberedListEntry =
        new(@"<\s*(?<number>\d+)\s*>\s*(?<text>.+)$", RegexOptions.Compiled);

    public Task<IReadOnlyList<string>> BuyShipWithoutTradeInAsync(
        string agentId,
        string shipType,
        string shipName,
        CancellationToken cancellationToken = default) =>
        BuyShipAsync(agentId, shipType, shipName, tradeIn: false, cancellationToken);

    public Task<IReadOnlyList<string>> BuyShipWithTradeInAsync(
        string agentId,
        string shipType,
        string shipName,
        CancellationToken cancellationToken = default) =>
        BuyShipAsync(agentId, shipType, shipName, tradeIn: true, cancellationToken);

    private async Task<IReadOnlyList<string>> BuyShipAsync(
        string agentId,
        string shipType,
        string shipName,
        bool tradeIn,
        CancellationToken cancellationToken)
    {
        ValidateAgentId(agentId);
        if (string.IsNullOrWhiteSpace(shipName) || shipName.Length > 30 ||
            shipName.Any(character => character is < ' ' or > '~'))
        {
            throw new ArgumentException("The ship name must be 1-30 printable ASCII characters.", nameof(shipName));
        }

        EnsureAtCommandPromptFor("Buying a ship");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool shipyardsVisited = false;
        bool purchaseOffered = false;
        bool shipLetterSent = false;
        bool shipListRequested = false;
        DateTimeOffset lastShipPageAt = startedAt;
        int shipPageTurns = 0;
        string? FindShipLetter() =>
            (getRecentServerLines?.Invoke() ?? [])
                .Where(line => line.Timestamp >= startedAt)
                .Select(line => ShipListEntry.Match(line.Text))
                .LastOrDefault(match => match.Success &&
                    match.Groups["name"].Value.Contains(shipType, StringComparison.OrdinalIgnoreCase))
                ?.Groups["letter"].Value;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"{shipType} purchase",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S"),
                // A Command prompt still arriving from the move into StarDock: skip it once, then send P again.
                new(new Regex(@"Command \[TL=", RegexOptions.IgnoreCase),
                    (_, use) => shipyardsVisited ? null : use == 0 ? PlanetDialogSkip : "P",
                    MaxUses: 2),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase),
                    (_, use) => use == 0 ? "S" : "Q",
                    MaxUses: 2, SettleFirst: true),
                new(new Regex(@"<Shipyards> Your option", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        if (!shipyardsVisited)
                        {
                            shipyardsVisited = true;
                            return "B";
                        }
                        return "Q";
                    },
                    MaxUses: 2),
                LimpetScrubStep(),
                // Without a trade-in the current ship (and everything aboard it) is kept.
                new(new Regex(@"trade in", RegexOptions.IgnoreCase), (_, _) => tradeIn ? "Y" : "N", MaxUses: 1),
                // After the trade-in offer: "Still interested ?"
                new(new Regex(@"Still interested", RegexOptions.IgnoreCase), (_, _) => "Y"),
                // Without a trade-in: "Oh! Big spender eh? ... You ready to deal?"
                new(new Regex(@"You ready to deal\?", RegexOptions.IgnoreCase), (_, _) => "Y"),
                // List once if needed and pick the class once. Asked again after the pick means it was refused
                // (too expensive): leave with Q rather than repeat the letter.
                new(new Regex(@"Which ship are you interested in", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        if (shipLetterSent || purchaseOffered)
                        {
                            return "Q";
                        }
                        if (FindShipLetter() is { } letter)
                        {
                            shipLetterSent = true;
                            return letter;
                        }
                        if (!shipListRequested)
                        {
                            shipListRequested = true;
                            return "?";
                        }
                        // The wanted class may be on a later page ("<+> Next Page").
                        if (shipPageTurns < 6 &&
                            (getRecentServerLines?.Invoke() ?? []).Any(line => line.Timestamp > lastShipPageAt &&
                                line.Text.Contains("<+> Next Page", StringComparison.OrdinalIgnoreCase)))
                        {
                            shipPageTurns++;
                            lastShipPageAt = DateTimeOffset.UtcNow;
                            return "+";
                        }
                        return "Q";
                    },
                    MaxUses: 10),
                new(new Regex(@"Want to buy it\?", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        purchaseOffered = true;
                        return "Y";
                    }),
                new(new Regex(@"What do you want to name this ship", RegexOptions.IgnoreCase),
                    (_, _) => purchaseOffered ? shipName : null,
                    AppendEnter: true,
                    FromServerLine: true),
                new(new Regex(@"set a password for this ship", RegexOptions.IgnoreCase), (_, _) => "N"),
                // Corporate, like the planets: the eXiled corp can use it.
                new(new Regex(@"\(C\)orporate ship or \(P\)ersonal ship", RegexOptions.IgnoreCase), (_, _) => "C"),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4)
            ],
            // A Command prompt still arriving from the move into StarDock once ended this dialog before P landed.
            prompt => shipyardsVisited && IsCommandPromptText(prompt),
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<string>> TowOwnedShipAsync(
        string agentId,
        string shipNameOrType,
        CancellationToken cancellationToken = default,
        bool manned = false)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Towing a ship");
        // W toggles the beam: asked while a tow is on, it only prints "You shut off your Tractor Beam." (observed
        // 2026-11-27 18:01: the CEO's second tow request dropped the spare it had locked, TransWarped out alone and
        // reported the swap ready). A beam switched off this way is locked again on the ship asked for.
        IReadOnlyList<string> first = await TowOnceAsync().ConfigureAwait(false);
        if (!first.Any(line => line.Contains("shut off your Tractor Beam", StringComparison.OrdinalIgnoreCase)))
        {
            return first;
        }
        EnsureAtCommandPromptFor("Towing a ship");
        IReadOnlyList<string> second = await TowOnceAsync().ConfigureAwait(false);
        return [.. first, .. second];

        async Task<IReadOnlyList<string>> TowOnceAsync()
        {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Tow control",
            "W",
            false,
            [
                new(new Regex(@"tow a manned ship", RegexOptions.IgnoreCase), (_, _) => manned ? "Y" : "N"),
                // A manned tow asks for the pilot (user transcript, 2026-11-27): "Who do you want to tow?" then
                // "Which Trader ? (Full or Partial Name) -". The escort passes the corp mate's trader name.
                new(new Regex(@"Which Trader \?", RegexOptions.IgnoreCase), (_, _) => shipNameOrType,
                    AppendEnter: true, FromServerLine: true, MaxUses: 1),
                new(new Regex(@"tow .+\?\s*\(Y/N\)|Is this the (?:one|trader|ship)", RegexOptions.IgnoreCase), (_, _) => manned ? "Y" : null, MaxUses: 2),
                // "Available Ships in Sector" rows: "   4   551 Imperial Meridi Corp   0   0   0  Imperial StarShip".
                // Not listed (a manned ship under another name, say): quit rather than tow the wrong ship.
                new(new Regex(@"Choose which ship to tow|Which ship do you want to tow", RegexOptions.IgnoreCase),
                    (_, _) => FindOwnedShipNumber(startedAt, shipNameOrType) ?? "Q",
                    AppendEnter: true)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        }
    }

    public async Task<ExpressWarpResult> ExpressWarpAsync(
        string agentId,
        int targetSector,
        Func<IReadOnlyList<int>, bool> mayCross,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        ArgumentNullException.ThrowIfNull(mayCross);
        if (targetSector <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetSector));
        }

        EnsureAtCommandPromptFor("Express move");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool engaged = false;
        IReadOnlyList<int> route = [];
        var tolls = new ExpressTolls();
        // Before the autopilot is engaged the questions belong to an earlier move, which the dialog itself ends.
        string? TollKey(string prompt) => !engaged ? null : tolls.Answer(prompt, (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= startedAt).Select(line => line.Text));
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Express move to {targetSector}",
            "M",
            false,
            [
                new(new Regex(@"To which Sector", RegexOptions.IgnoreCase),
                    (_, _) => targetSector.ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true),
                new(new Regex(@"engage the TransWarp drive", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"really want to warp there", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"Engage the Autopilot", RegexOptions.IgnoreCase), (_, _) =>
                {
                    route = ExpressRoute.Parse((getRecentServerLines?.Invoke() ?? [])
                        .Where(line => line.Timestamp >= startedAt).Select(line => line.Text), targetSector);
                    engaged = route.Count > 1 && mayCross(route);
                    return engaged ? "E" : "N";
                }),
                // Small tolls are paid on the way; a copy of a question that has its answer is passed over.
                new(new Regex(@"^\s*Option\?\s*\([^)]*\)|Do you want to pay it|Stop in this sector \([^)]*\).*\[N\] \?\s*$", RegexOptions.IgnoreCase),
                    (match, _) => engaged ? TollKey(match.Value) ?? PlanetDialogSkip : null,
                    MaxUses: 2000)
            ],
            // Fighters that ask more than a small toll stop the autopilot at their question: the caller's own fighter routine answers it.
            prompt => IsCommandPromptText(prompt) || engaged && tolls.GivesUp(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        bool Arrived() => (getRecentServerLines?.Invoke() ?? []).Any(line => line.Timestamp >= startedAt &&
            Regex.IsMatch(line.Text, $@"^\s*Sector\s*:\s*{targetSector}\b"));
        // A fighter or radio report redisplays the Command prompt while the ship is still under way: wait for the arrival itself.
        for (int waited = 0; engaged && IsCommandPromptText(result.FinalPrompt) && !Arrived() && waited < 32; waited++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
        bool arrived = engaged && Arrived();
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[Express] to {targetSector}: route {string.Join('>', route)}; {(arrived ? "arrived" : engaged ? "stopped on the way" : "declined")}; {tolls.Paid} toll(s) paid.\n");
        return new ExpressWarpResult(arrived, engaged, route);
    }

    public async Task<TransWarpOutcome> TransWarpAsync(
        string agentId,
        int targetSector,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (targetSector <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetSector));
        }

        EnsureAtCommandPromptFor("TransWarp");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool autopilotOffered = false;
        bool BeamMissing() => (getRecentServerLines?.Invoke() ?? [])
            .Any(line => line.Timestamp >= startedAt &&
                         line.Text.Contains("No locating beam found", StringComparison.OrdinalIgnoreCase));
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"TransWarp to {targetSector}",
            "M",
            false,
            [
                new(new Regex(@"To which Sector", RegexOptions.IgnoreCase),
                    (_, _) => targetSector.ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true),
                new(new Regex(@"engage the TransWarp drive", RegexOptions.IgnoreCase), (_, _) => "Y"),
                // After "TransWarp Locked": "All Systems Ready, shall we engage?" (declined if no beam was found).
                new(new Regex(@"shall we engage", RegexOptions.IgnoreCase), (_, _) => BeamMissing() ? "N" : "Y"),
                // A route through avoided sectors is never taken blind.
                new(new Regex(@"really want to warp there", RegexOptions.IgnoreCase), (_, _) => "N"),
                // No fighter beacon at the target: never jump blind, the ship can land anywhere (observed 2026-11-28 18:10:
                // the CEO's TransWarp to an earner with no fighters stopped at this question and sat there).
                new(new Regex(@"make this jump blind", RegexOptions.IgnoreCase), (_, _) => "N"),
                // No TransWarp drive: the game plots a normal course and offers its autopilot. Decline; the caller
                // travels hop by hop.
                new(new Regex(@"Engage the Autopilot", RegexOptions.IgnoreCase), (_, _) =>
                {
                    autopilotOffered = true;
                    return "N";
                }),
                // After "TransWarp Locked" the jump is confirmed; without a beam it is declined.
                new(new Regex(@"\(Y/N\)|\[Y/N\]|\[N\]\s*\?|\[Y\]\s*\?", RegexOptions.IgnoreCase),
                    (_, _) => BeamMissing() ? "N" : "Y",
                    MaxUses: 3)
            ],
            prompt => IsCommandPromptText(prompt),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[TransWarp] to {targetSector}: {string.Join(" / ", lines.Select(text => text.Trim()).Where(text => text.Length > 0).TakeLast(6))}\n");
        if (autopilotOffered)
        {
            return TransWarpOutcome.NoDrive;
        }
        if (lines.Any(text => text.Contains("not have enough Fuel Ore", StringComparison.OrdinalIgnoreCase)))
        {
            return TransWarpOutcome.NotEnoughFuel;
        }
        if (lines.Any(text => text.Contains("No locating beam found", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("make this jump blind", StringComparison.OrdinalIgnoreCase)))
        {
            return TransWarpOutcome.NoLocatorBeam;
        }
        return lines.Any(text => Regex.IsMatch(text, $@"^\s*Sector\s*:\s*{targetSector}\b"))
            ? TransWarpOutcome.Arrived
            : TransWarpOutcome.Refused;
    }

    public async Task<IReadOnlyList<string>> DeployFightersAsync(
        string agentId,
        int count,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (count < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        EnsureAtCommandPromptFor("Deploying fighters");
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Fighter deployment",
            "F",
            false,
            [
                new(new Regex(@"How many fighters do you want defending this sector", RegexOptions.IgnoreCase),
                    (_, _) => count.ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true,
                    FromServerLine: true),
                new(new Regex(@"\(C\)orporate|Corporate or Personal", RegexOptions.IgnoreCase), (_, _) => "C", FromServerLine: true),
                new(new Regex(@"\(D\)efensive|Offensive or|\(T\)oll", RegexOptions.IgnoreCase), (_, _) => "D", FromServerLine: true)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    /// <summary>
    /// A HoloShip in distress (user, 2026-11-27): drop a beacon, dock at the port and wait there while the capture pilot
    /// TransWarps in; leave when it arrives (or the alien goes) or the hold runs out. Nothing is traded.
    /// </summary>
    public async Task<IReadOnlyList<string>> ShelterInPortAsync(
        string agentId,
        TimeSpan hold,
        IReadOnlyList<string> releaseOn,
        CancellationToken cancellationToken = default,
        Func<bool>? release = null)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Sheltering in port");
        using IDisposable haggleSuspended = SuspendNativeHaggleForDialog("Sheltering in port");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool held = false;
        bool Released() => release?.Invoke() == true || (getRecentServerLines?.Invoke() ?? [])
            .Any(line => line.Timestamp >= startedAt &&
                         releaseOn.Any(signal => signal.Length > 0 && line.Text.Contains(signal, StringComparison.OrdinalIgnoreCase)));
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Port shelter",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "T"),
                // Docked at the first trade question: wait here, then decline every trade on the way out.
                new(new Regex(@"How many holds of .+ do you want to (?:buy|sell) \[", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        if (!held)
                        {
                            held = true;
                            while (DateTimeOffset.UtcNow - startedAt < hold && !Released() && !cancellationToken.IsCancellationRequested)
                            {
                                Thread.Sleep(250);
                            }
                        }
                        return "0";
                    },
                    AppendEnter: true, MaxUses: 4),
                new(new Regex(@"Your offer \[", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3),
                new(new Regex(@"Which item do you wish to buy\?", RegexOptions.IgnoreCase), (_, _) => "Q", MaxUses: 2)
            ],
            IsCommandPromptText,
            cancellationToken,
            hold + TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        TWXProxy.Core.GlobalModules.DebugLog($"[Distress] sheltered in port {(DateTimeOffset.UtcNow - startedAt).TotalSeconds:0}s{(Released() ? ", released by signal" : string.Empty)}.\n");
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    public async Task<int> BuyFuelOreAsync(
        string agentId,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        await EnsureAtCommandPromptForAsync("Buying Fuel Ore", cancellationToken).ConfigureAwait(false);
        using IDisposable haggleSuspended = SuspendNativeHaggleForDialog("Buying Fuel Ore");
        int bought = 0;
        await RunPlanetDialogAsync(
            "Fuel Ore purchase",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "T"),
                new(new Regex(@"How many holds of Fuel Ore do you want to buy \[(?<max>[\d,]+)\]", RegexOptions.IgnoreCase),
                    (match, _) =>
                    {
                        int max = int.Parse(match.Groups["max"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                            CultureInfo.InvariantCulture);
                        bought = Math.Clamp(quantity, 0, max);
                        return bought.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true),
                // Everything else this port offers is declined.
                new(new Regex(@"How many holds of .+ do you want to (?:buy|sell) \[", RegexOptions.IgnoreCase),
                    (_, _) => "0", AppendEnter: true, MaxUses: 3),
                // Accept the asking price for the fuel (the haggle margin is small next to the turns a jump saves).
                new(new Regex(@"Your offer \[", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3),
                // Class 0/9 ports (Sol, StarDock) sell holds, fighters and shields, never fuel: back out.
                new(new Regex(@"Which item do you wish to buy\?", RegexOptions.IgnoreCase), (_, _) => "Q", MaxUses: 2)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return bought;
    }

    private static readonly Regex StarDockAreaPrompt =
        new(@"^\s*<(StarDock|Shipyards|Hardware Emporium|Galactic Bank|FedPolice|Tavern|Libram)[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // Anchored on the menu tag alone: "<StarDock> Where to? (?=Help)" ends in ")" (observed 2026-11-28 17:30: the CEO sat at
    // it for 18 minutes through four inactivity warnings because an earlier pattern required a trailing "?").

    private static string ProductName(PlanetProduct product) => product switch
    {
        PlanetProduct.FuelOre => "Fuel Ore",
        PlanetProduct.Organics => "Organics",
        _ => "Equipment"
    };

    public async Task<int> BuyPortProductAsync(
        string agentId,
        PlanetProduct product,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        await WaitForCommandPromptAsync(cancellationToken).ConfigureAwait(false); // corp-e's 02, just arrived, could not buy its load (2026-12-28 16:19:58)
        EnsureAtCommandPromptFor($"Buying {ProductName(product)}");
        using IDisposable haggleSuspended = SuspendNativeHaggleForDialog($"Buying {ProductName(product)}");
        string name = Regex.Escape(ProductName(product));
        int bought = 0;
        await RunPlanetDialogAsync(
            $"{ProductName(product)} purchase",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "T"),
                new(new Regex($@"How many holds of {name} do you want to buy \[(?<max>[\d,]+)\]", RegexOptions.IgnoreCase),
                    (match, _) =>
                    {
                        int max = int.Parse(match.Groups["max"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                            CultureInfo.InvariantCulture);
                        bought = Math.Clamp(quantity, 0, max);
                        return bought.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true),
                // Everything else this port offers is declined (sells first: SSM sells before it steals).
                new(new Regex(@"How many holds of .+ do you want to (?:buy|sell) \[", RegexOptions.IgnoreCase),
                    (_, _) => "0", AppendEnter: true, MaxUses: 3),
                new(new Regex(@"Your offer \[", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3),
                new(new Regex(@"Which item do you wish to buy\?", RegexOptions.IgnoreCase), (_, _) => "Q", MaxUses: 2)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return bought;
    }

    private static readonly Regex CorporateMenuPrompt = new(@"Corporate command", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static void ValidateGameText(string value, int maximumLength, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumLength ||
            value.Any(character => character is < ' ' or > '~' or '*' or '^'))
        {
            throw new ArgumentException($"The value must be 1-{maximumLength} printable characters.", parameterName);
        }
    }

    private static readonly Regex CatalogEntry = new(@"^\s*<(?<letter>[A-Z])>\s+(?<name>\S.*?)\s*$", RegexOptions.Compiled);

    public async Task<IReadOnlyList<string>> ReadComputerCatalogAsync(
        string agentId,
        bool planetTypes,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor(planetTypes ? "Reading planet types" : "Reading the ship catalog");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string menuKey = planetTypes ? "J" : "C";
        // Entries are tracked by name: page 2 reuses the letters A-I, so tracking letters skipped every page-2 ship
        // (observed 2026-11-27: no spec for the Nova, Galaxy, Defiant or any other page-2 hull was ever read).
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var specMarks = new List<(DateTimeOffset At, string Name)>();
        // The recent-line buffer rolls over during a long read (observed 2026-11-27: only the last 15 of 26 sheets
        // survived to the end), so lines are collected as the dialog goes.
        var collected = new SortedDictionary<(DateTimeOffset, string), MtcServerPrompt>();
        void Collect()
        {
            foreach (MtcServerPrompt line in (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= startedAt))
            {
                collected.TryAdd((line.Timestamp, line.Text), line);
            }
        }
        DateTimeOffset listAskedAt = startedAt;
        bool relist = true;
        int pageTurns = 0;
        int emptyPages = 0;
        bool opened = false;
        bool done = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            planetTypes ? "Planet type catalog" : "Ship catalog",
            "C",
            false,
            [
                new(new Regex(@"Computer command", RegexOptions.IgnoreCase), (_, use) =>
                {
                    if (opened)
                    {
                        // Leave once: a repeated prompt must not send a second Q to the main Command prompt (Quit).
                        return use <= 1 ? "Q" : PlanetDialogSkip;
                    }
                    opened = true;
                    return menuKey;
                }, MaxUses: 3),
                new(new Regex(@"Which (?:ship|planet type) are you interested in", RegexOptions.IgnoreCase), (_, _) =>
                {
                    Collect();
                    if (done)
                    {
                        return "Q";
                    }
                    // After a spec sheet the list is out of view: ask for it again, then pick from that listing.
                    if (relist)
                    {
                        relist = false;
                        listAskedAt = DateTimeOffset.UtcNow;
                        return "?";
                    }
                    MtcServerPrompt[] listing = (getRecentServerLines?.Invoke() ?? [])
                        .Where(line => line.Timestamp >= listAskedAt)
                        .ToArray();
                    Match? next = listing
                        .Select(line => CatalogEntry.Match(line.Text))
                        .FirstOrDefault(match => match.Success && match.Groups["letter"].Value != "Q" &&
                                                 !read.Contains(match.Groups["name"].Value.Trim()));
                    if (next is not null)
                    {
                        string name = next.Groups["name"].Value.Trim();
                        read.Add(name);
                        specMarks.Add((DateTimeOffset.UtcNow, name));
                        relist = true;
                        emptyPages = 0;
                        return next.Groups["letter"].Value;
                    }
                    // Nothing new on this page: turn it. Two pages in a row with nothing new means every page is read.
                    if (emptyPages < 2 && pageTurns < 12 &&
                        listing.Any(line => line.Text.Contains("<+> Next Page", StringComparison.OrdinalIgnoreCase)))
                    {
                        emptyPages++;
                        pageTurns++;
                        listAskedAt = DateTimeOffset.UtcNow;
                        return "+";
                    }
                    done = true;
                    return "Q";
                }, MaxUses: 120),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 80),
                // Spec sheets print "Maximum Holds:"-style labels that look like questions; they are only display.
                new(new Regex(@".", RegexOptions.IgnoreCase), (_, _) => PlanetDialogSkip, MaxUses: 600)
            ],
            IsMainCommandPromptText,
            cancellationToken,
            TimeSpan.FromSeconds(240)).ConfigureAwait(false);
        // "Ship spec: <name>" before each sheet's first line, so the reader can tell which hull each sheet describes.
        Collect();
        foreach (MtcServerPrompt line in result.Lines)
        {
            collected.TryAdd((line.Timestamp, line.Text), line);
        }
        var lines = new List<string>();
        int mark = 0;
        foreach (MtcServerPrompt line in collected.Values)
        {
            while (mark < specMarks.Count && line.Timestamp >= specMarks[mark].At)
            {
                lines.Add($"{(planetTypes ? "Planet type spec" : "Ship spec")}: {specMarks[mark].Name}");
                mark++;
            }
            string text = line.Text.TrimEnd();
            if (text.Length > 0)
            {
                lines.Add(text);
            }
        }
        TWXProxy.Core.GlobalModules.DebugLog($"[Catalog] {(planetTypes ? "planet types" : "ships")}: read {read.Count} entries, {lines.Count} lines.\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> CreateCorporationAsync(
        string agentId,
        string corporationName,
        string password,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        ValidateGameText(corporationName, 30, nameof(corporationName));
        ValidateGameText(password, 10, nameof(password));
        EnsureAtCommandPromptFor("Creating a corporation");
        bool requested = false;
        bool passwordSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Corporation creation",
            "T",
            false,
            [
                new(CorporateMenuPrompt, (_, _) =>
                {
                    if (requested)
                    {
                        return "Q";
                    }
                    requested = true;
                    return "M";
                }, MaxUses: 3),
                // Mombot: "<Create New Corporation>", name * Y, password * Y. The questions end without "?"
                // ("Enter Corp name"), so they are answered as plain lines too.
                // Anchored to the bare question: the game echoes "Enter Corp name Meridian Collective", which once
                // drew a second answer that landed on "... is what you want?" as a No.
                new(new Regex(@"^\s*Enter Corp password\s*$", RegexOptions.IgnoreCase), (_, _) =>
                {
                    passwordSent = true;
                    return password;
                }, AppendEnter: true, MaxUses: 1, FromServerLine: true),
                new(new Regex(@"^\s*Enter Corp name\s*$", RegexOptions.IgnoreCase),
                    (_, _) => passwordSent ? null : corporationName,
                    AppendEnter: true, MaxUses: 1, FromServerLine: true),
                // "Meridian Collective is what you want?" confirms the name (and the password after it).
                new(new Regex(@"\(Y/N\)|\[Y\]|\[N\]|correct\?|Is this|sure\?|is what you want", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 4),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Corp] create '{corporationName}': {string.Join(" / ", lines.TakeLast(14))}\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> GiveCreditsToCorpMateAsync(
        string agentId,
        string mateName,
        long amount,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        ValidateGameText(mateName, 40, nameof(mateName));
        if (amount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(amount));
        }

        EnsureAtCommandPromptFor("Transferring credits to a corp mate");
        bool requested = false;
        bool amountSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Corp credit transfer",
            "T",
            false,
            [
                // corp-inc.ts: "t c", then "<mate>... (Y/N) [N]?" per associate in the sector, "t" (to), amount.
                new(CorporateMenuPrompt, (_, _) =>
                {
                    if (requested)
                    {
                        return "Q";
                    }
                    requested = true;
                    return "C";
                }, MaxUses: 3),
                new(new Regex(@"(?<who>.+?)\s*\(Y/N\)\s*\[N\]\s*\?", RegexOptions.IgnoreCase), (match, _) =>
                    !amountSent && match.Groups["who"].Value.Contains(mateName, StringComparison.OrdinalIgnoreCase) ? "Y" : "N",
                    MaxUses: 8),
                new(new Regex(@"\(T\)ransfer|\(T\)o|to or from|\(F\)rom", RegexOptions.IgnoreCase), (_, _) => "T", MaxUses: 2),
                new(new Regex(@"How much to transfer|How much|How many|credits do you want|amount", RegexOptions.IgnoreCase), (_, _) =>
                {
                    amountSent = true;
                    return amount.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: 1),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Corp] give {amount:N0} credits to {mateName}: {string.Join(" / ", lines.TakeLast(10))}\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> LeaveCorporationAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Leaving the corporation");
        bool requested = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Corporation leave",
            "T",
            false,
            [
                // Mombot drop: "t x y" then "Ok!  You're off the Corp".
                new(CorporateMenuPrompt, (_, _) =>
                {
                    if (requested)
                    {
                        return "Q";
                    }
                    requested = true;
                    return "X";
                }, MaxUses: 3),
                new(new Regex(@"\(Y/N\)|\[Y\]|\[N\]|sure", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 3),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Corp] leave: {string.Join(" / ", lines.TakeLast(10))}\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> JoinCorporationAsync(
        string agentId,
        int corporationNumber,
        string password,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        ValidateGameText(password, 10, nameof(password));
        if (corporationNumber < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(corporationNumber));
        }

        EnsureAtCommandPromptFor("Joining a corporation");
        bool requested = false;
        bool numberSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Corporation join",
            "T",
            false,
            [
                new(CorporateMenuPrompt, (_, _) =>
                {
                    if (requested)
                    {
                        return "Q";
                    }
                    requested = true;
                    return "J";
                }, MaxUses: 3),
                // Mombot: "T J" <number>* then "Enter the Password to join" <password>*, "Welcome Aboard".
                // "Which Corp number do you wish to join?" then "Enter the Password to join -" (a plain line). The
                // password is only sent after the number: a racing reply once typed the number into the password.
                new(new Regex(@"Which Corp number|Corp(?:oration)?\s*(?:number|#)|join which", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        numberSent = true;
                        return corporationNumber.ToString(CultureInfo.InvariantCulture);
                    }, AppendEnter: true, MaxUses: 1),
                new(new Regex(@"Password to join|Password", RegexOptions.IgnoreCase), (_, _) => numberSent ? password : null,
                    AppendEnter: true, MaxUses: 1, FromServerLine: true),
                new(new Regex(@"\(Y/N\)|\[Y\]|\[N\]", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 3),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Corp] join #{corporationNumber}: {string.Join(" / ", lines.TakeLast(14))}\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> SetSubspaceChannelAsync(
        string agentId,
        int channel,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (channel is < 1 or > 60000)
        {
            throw new ArgumentOutOfRangeException(nameof(channel));
        }

        EnsureAtCommandPromptFor("Setting the sub-space channel");
        bool settingsOpened = false;
        bool channelSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Sub-space channel",
            "C",
            false,
            [
                new(new Regex(@"Computer command", RegexOptions.IgnoreCase), (_, use) =>
                {
                    if (settingsOpened)
                    {
                        // Leave once: a repeated prompt must not send a second Q to the main Command prompt (Quit).
                        return use <= 1 ? "Q" : PlanetDialogSkip;
                    }
                    settingsOpened = true;
                    return "N";
                }, MaxUses: 3),
                new(new Regex(@"channel", RegexOptions.IgnoreCase), (_, _) =>
                {
                    channelSent = true;
                    return channel.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: 2),
                // The settings menu ("Settings command (?=Help) [Q]"): 4 is "Sub-space radio channel"; Q leaves once set.
                new(new Regex(@"Settings command|\?\s*$|:\s*$", RegexOptions.IgnoreCase), (_, _) => channelSent ? "Q" : "4", MaxUses: 4),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Corp] channel {channel}: {string.Join(" / ", lines.TakeLast(10))}\n");
        return lines;
    }

    private static readonly Regex SilenceSettingLine =
        new(@"Silence ALL messages\s*-\s*(?<state>Yes|No)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SilenceToggledLine =
        new(@"^\s*(?<state>Silencing|Displaying) all messages\.\s*$", RegexOptions.Compiled);

    /// <summary>
    /// Sets the silence with the game's own "|" key ("Global to toggle silence mode", GAME_INSTRUCTIONS.md), as the TWX scripts
    /// do: one key, and the game answers with the new state, so there is no menu to be lost in during a flood (2026-12-24
    /// 09:40: the menu took 17 seconds and failed after the 7 had worked). Without an answer the settings menu is used.
    /// </summary>
    public async Task<bool?> SetMessageSilenceAsync(
        string agentId,
        bool silenced,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        await EnsureRadioIsClearAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        // The key only toggles: a first press the wrong way is answered with the state, and a second one puts it right.
        for (int press = 0; press < 2; press++)
        {
            EnsureAtCommandPromptFor(silenced ? "Silencing messages" : "Restoring messages");
            DateTimeOffset pressedAt = DateTimeOffset.UtcNow;
            MtcRpcActionResult sent = await submitCommand("|", false).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!sent.Success)
            {
                throw new InvalidOperationException($"MTC rejected the message silence key: {sent.Message}");
            }
            bool? state = null;
            while (state is null && DateTimeOffset.UtcNow - pressedAt < TimeSpan.FromSeconds(6))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
                state = (getRecentServerLines?.Invoke() ?? [])
                    .Where(line => line.Timestamp >= pressedAt)
                    .Select(line => SilenceToggledLine.Match(line.Text))
                    .Where(match => match.Success)
                    .Select(match => (bool?)(match.Groups["state"].Value == "Silencing"))
                    .LastOrDefault();
            }
            TWXProxy.Core.GlobalModules.DebugLog($"[Settings] silence key: wanted={silenced}, now={state?.ToString() ?? "no answer"}\n");
            if (state is null)
            {
                break;
            }
            if (state == silenced)
            {
                return state;
            }
        }
        return await SetMessageSilenceFromMenuAsync(agentId, silenced, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a critical script in silence (user, 2026-12-26). It never stops the script from starting, and the worker turns
    /// messages on again once the script has ended, however it ended.
    /// </summary>
    private async Task SilenceForScriptAsync(string agentId, string scriptName, CancellationToken cancellationToken)
    {
        try
        {
            await SetMessageSilenceAsync(agentId, true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or InvalidDataException)
        {
            TWXProxy.Core.GlobalModules.DebugLog($"[Settings] {scriptName} runs with messages on: {exception.Message}\n");
        }
    }

    private async Task EndScriptSilenceAsync(string agentId, string scriptName)
    {
        try
        {
            await SetMessageSilenceAsync(agentId, false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or InvalidDataException)
        {
            TWXProxy.Core.GlobalModules.DebugLog($"[Settings] messages not restored after {scriptName}: {exception.Message}\n");
        }
    }

    /// <summary>
    /// Sets Computer, Personal Settings, (7) Silence ALL messages (user, 2026-12-22: C N 7 toggles it; useful during a
    /// fighter-report flood, not for long, since it hides every message). The menu shows the current state; 7 is pressed only
    /// when it differs. Returns the state the menu showed last, or null when it never showed.
    /// </summary>
    private async Task<bool?> SetMessageSilenceFromMenuAsync(
        string agentId,
        bool silenced,
        CancellationToken cancellationToken)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor(silenced ? "Silencing messages" : "Restoring messages");
        bool settingsOpened = false;
        bool toggled = false;
        bool done = false;
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool? ShownState()
        {
            MtcServerPrompt? shown = (getRecentServerLines?.Invoke() ?? [])
                .Where(line => line.Timestamp >= startedAt)
                .LastOrDefault(line => SilenceSettingLine.IsMatch(line.Text));
            return shown is null
                ? null
                : SilenceSettingLine.Match(shown.Text).Groups["state"].Value.Equals("Yes", StringComparison.OrdinalIgnoreCase);
        }
        PlanetDialogResult result = await RunPlanetDialogAsync(
            silenced ? "Silence messages" : "Restore messages",
            "C",
            false,
            [
                new(new Regex(@"Computer command", RegexOptions.IgnoreCase), (_, use) =>
                {
                    if (settingsOpened)
                    {
                        // Leave once: a repeated prompt must not send a second Q to the main Command prompt (Quit).
                        return use <= 1 ? "Q" : PlanetDialogSkip;
                    }
                    settingsOpened = true;
                    return "N";
                }, MaxUses: 3),
                new(new Regex(@"Settings command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!toggled && !done && ShownState() is { } state && state != silenced)
                    {
                        toggled = true;
                        return "7";
                    }
                    done = true;
                    return "Q";
                }, MaxUses: 4, SettleFirst: true),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            // Done only once the settings were opened: in a toll flood a reprinted Command prompt came between the C and the
            // Computer menu, ended the dialog at once and left corp-b's 03 in the Computer menu (2026-12-24 00:49).
            prompt => settingsOpened && IsMainCommandPromptText(prompt),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        bool? finalState = lines.Where(line => SilenceSettingLine.IsMatch(line))
            .Select(line => (bool?)SilenceSettingLine.Match(line).Groups["state"].Value.Equals("Yes", StringComparison.OrdinalIgnoreCase))
            .LastOrDefault();
        // A toggle the game did not redisplay is taken as made.
        if (toggled && finalState == !silenced)
        {
            finalState = silenced;
        }
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[Settings] silence {(silenced ? "on" : "off")}: toggled={toggled}, shown={finalState?.ToString() ?? "unknown"} / {string.Join(" / ", lines.TakeLast(6))}\n");
        return finalState;
    }

    /// <summary>MTC's own list of running scripts decides: the agent's World Trade flag can be off while the script runs on.</summary>
    private int _dialogsUnderWay;

    private async Task EnsureRadioIsClearAsync()
    {
        // A dialog shows the Command prompt before its keys are echoed: a corp message was typed into a ship transport under way (2026-12-26).
        for (int wait = 0; Volatile.Read(ref _dialogsUnderWay) > 0; wait++)
        {
            if (wait >= 40)
            {
                throw new InvalidOperationException("Another game dialog is under way; the radio message was not sent.");
            }
            await Task.Delay(250).ConfigureAwait(false);
        }
        if (getRunningScripts is not null &&
            GameKeySafety.RadioRefusal(await getRunningScripts().ConfigureAwait(false)) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }
    }

    public async Task SendFederationMessageAsync(
        string agentId,
        string message,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        ValidateGameText(message, 155, nameof(message));
        await EnsureRadioIsClearAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        EnsureAtCommandPromptFor("Sending a Federation comm-link message");
        MtcRpcActionResult sent = await submitCommand(GameKeySafety.RadioKeys('`', message), true)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!sent.Success)
        {
            throw new InvalidOperationException($"MTC rejected the Federation comm-link message: {sent.Message}");
        }
        TWXProxy.Core.GlobalModules.DebugLog($"[FedComm] said: {message}\n");
    }

    public async Task SendSubspaceMessageAsync(
        string agentId,
        string message,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        ValidateGameText(message, 200, nameof(message));
        await EnsureRadioIsClearAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        EnsureAtCommandPromptFor("Sending a sub-space message");
        MtcRpcActionResult sent = await submitCommand(GameKeySafety.RadioKeys('\'', message), true)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!sent.Success)
        {
            throw new InvalidOperationException($"MTC rejected the sub-space message: {sent.Message}");
        }
        TWXProxy.Core.GlobalModules.DebugLog($"[Corp] subspace: {message}\n");
    }

    private static readonly Regex HoldUnitCostLine =
        new(@"Cargo holds\s*:\s*(?<cost>[\d,]+)\s*credits\s*/\s*next hold\s+(?<available>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FighterUnitCostLine =
        new(@"Fighters\s*:\s*(?<cost>[\d,]+)\s*credits per fighter", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ShieldUnitCostLine =
        new(@"Shield Points\s*:\s*(?<cost>[\d,]+)\s*credits per point", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Limpet mines let other corps track a ship (user, 2026-11-27: earners and gridders pick them up without noticing).
    /// Entering StarDock's shipyards offers a paid scan and removal; Mombot's scrub answers it "Y" ("p ss ys"), and
    /// "After an intensive scanning search, they find and remove the Limpet" confirms it. Every shipyard visit accepts.
    /// </summary>
    private static PlanetDialogStep LimpetScrubStep() =>
        new(new Regex(@"limpet.*\?|\(Y/N\).*limpet", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 2);

    public async Task<IReadOnlyList<string>> BuyStarDockDefensesAsync(
        string agentId,
        long budget,
        CancellationToken cancellationToken = default,
        bool includeHolds = true,
        bool classZeroPort = false,
        bool holdsFirst = false)
    {
        ValidateAgentId(agentId);
        if (budget < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(budget));
        }

        EnsureAtCommandPromptFor("Buying fighters and shields");
        // StarDock: P, S (StarDock), S (Shipyards), P, then the A/B/C item menu. A Class 0 port (Sol in sector 1,
        // Rylos, Alpha Centauri) sells the same holds/fighters/shields when traded at (P, T) - user, 2026-11-25.
        string dockChoice = classZeroPort ? "T" : "S";
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool holdsDone = !includeHolds;
        bool fightersDone = false;
        bool shieldsDone = false;
        long spent = 0;
        int? UnitCost(Regex pattern) => (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= startedAt)
            .Select(line => pattern.Match(line.Text))
            .LastOrDefault(match => match.Success) is { } costMatch &&
            int.TryParse(costMatch.Groups["cost"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                NumberStyles.None, CultureInfo.InvariantCulture, out int cost) && cost > 0
                ? cost
                : null;
        string Quantity(Match match, Regex costPattern, long share)
        {
            int max = int.Parse(match.Groups["max"].Value.Replace(",", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture);
            int unit = UnitCost(costPattern) ?? int.MaxValue;
            long affordable = unit == int.MaxValue ? 0 : Math.Max(0, share) / unit;
            int quantity = (int)Math.Clamp(affordable, 0, max);
            spent += (long)quantity * (unit == int.MaxValue ? 0 : unit);
            return quantity.ToString(CultureInfo.InvariantCulture);
        }
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Fighter and shield purchase",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => dockChoice),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "S" : "Q", MaxUses: 2, SettleFirst: true),
                new(new Regex(@"<Shipyards> Your option", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "P" : "Q", MaxUses: 2),
                LimpetScrubStep(),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4),
                // A cargo holds (trading income), B fighters, C shields, then leave.
                new(new Regex(@"Which item do you wish to buy\?", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!holdsDone)
                    {
                        holdsDone = true;
                        if ((getRecentServerLines?.Invoke() ?? [])
                                .Where(line => line.Timestamp >= startedAt)
                                .Select(line => HoldUnitCostLine.Match(line.Text))
                                .LastOrDefault(match => match.Success) is { } holdLine &&
                            int.TryParse(holdLine.Groups["available"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                                NumberStyles.None, CultureInfo.InvariantCulture, out int available) && available > 0)
                        {
                            return "A";
                        }
                    }
                    // Shields first: Game X shields (127 cr) are cheaper than fighters (222 cr) and absorb the first
                    // hits; a 150k re-arm after a Dominion attack bought 405 fighters and left only 469 shields.
                    return !shieldsDone ? "C" : !fightersDone ? "B" : "Q";
                }, MaxUses: 5),
                new(new Regex(@"How many Cargo Holds do you want installed", RegexOptions.IgnoreCase), (_, _) =>
                {
                    // 40% of the budget, or 80% for a ship whose holds are to earn the rest.
                    Match? holdLine = (getRecentServerLines?.Invoke() ?? [])
                        .Where(line => line.Timestamp >= startedAt)
                        .Select(line => HoldUnitCostLine.Match(line.Text))
                        .LastOrDefault(match => match.Success);
                    if (holdLine is null ||
                        !int.TryParse(holdLine.Groups["cost"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                            NumberStyles.None, CultureInfo.InvariantCulture, out int holdCost) ||
                        !int.TryParse(holdLine.Groups["available"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                            NumberStyles.None, CultureInfo.InvariantCulture, out int holdAvailable))
                    {
                        return "0";
                    }
                    int holds = CargoHoldPrices.Affordable(holdCost, holdAvailable, budget * (holdsFirst ? 8 : 4) / 10);
                    spent += CargoHoldPrices.Total(holdCost, holds);
                    return holds.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true),
                new(new Regex(@"still interested in buying them", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 2),
                new(new Regex(@"How many .*fighters do you want to buy \(Max (?<max>[\d,]+)\)", RegexOptions.IgnoreCase),
                    (match, _) =>
                    {
                        fightersDone = true;
                        return Quantity(match, FighterUnitCostLine, budget - spent);
                    }, AppendEnter: true),
                new(new Regex(@"How many shield armor points do you want to buy \(Max (?<max>[\d,]+)\)", RegexOptions.IgnoreCase),
                    (match, _) =>
                    {
                        shieldsDone = true;
                        // At most half the budget (the prompt's Max also caps it at the shields still missing): a
                        // fresh Constellation spent all 165k on 1,267 shields and left StarDock with 0 fighters.
                        return Quantity(match, ShieldUnitCostLine, Math.Min(budget - spent, budget / 2));
                    }, AppendEnter: true),
                new(new Regex(@"still interested", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 2),
                // Last resort: a StarDock menu the steps above have used up (observed 2026-12-05: 05 and 01 stopped on
                // "<StarDock> Where to?" and "<Shipyards> Your option" once their answers ran out). Leaving it with Q
                // lets the session get back to the Command prompt.
                new(new Regex(@"^\s*<(StarDock|Shipyards)>", RegexOptions.IgnoreCase), (_, _) => "Q", MaxUses: 6)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Outfit] budget {budget:N0}, spent about {spent:N0}: {string.Join(" / ", lines.TakeLast(8))}\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> BuyShieldPointsAsync(
        string agentId,
        int points,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (points < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(points));
        }

        EnsureAtCommandPromptFor("Buying shield points");
        bool bought = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Shield purchase",
            "P",
            false,
            [
                // StarDock: land (S), Shipyards (S), then P opens holds/fighters/shields; back out with Q after.
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S"),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "S" : "Q", MaxUses: 2, SettleFirst: true),
                new(new Regex(@"<Shipyards> Your option", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "P" : "Q", MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3),
                // The hardware menu: C is shield points; leave once they are bought.
                new(new Regex(@"Which item do you wish to buy\?", RegexOptions.IgnoreCase), (_, _) => bought ? "Q" : "C",
                    MaxUses: 3),
                new(new Regex(@"How many shield armor points do you want to buy \(Max (?<max>[\d,]+)\)", RegexOptions.IgnoreCase),
                    (match, _) =>
                    {
                        bought = true;
                        int max = int.Parse(match.Groups["max"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                            CultureInfo.InvariantCulture);
                        return Math.Clamp(points, 0, max).ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true),
                new(new Regex(@"still interested", RegexOptions.IgnoreCase), (_, _) => "Y")
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<string>> AttackPortAsync(
        string agentId,
        int fighters,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (fighters < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(fighters));
        }

        EnsureAtCommandPromptFor("Attacking a port");
        bool waveSent = false;
        DateTimeOffset attackStartedAt = DateTimeOffset.UtcNow;
        bool FederationPortWarned() => (getRecentServerLines?.Invoke() ?? [])
            .Any(line => line.Timestamp >= attackStartedAt &&
                         line.Text.Contains("Federation port", StringComparison.OrdinalIgnoreCase));
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Port attack",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "A" : "Q",
                    MaxUses: 2),
                // Confirmations ("Attack this port?", "Are you sure?") before the wave; never a Federation port
                // ("Attacks on Federation ports are prohibited!" preceded a 675-point barrage that destroyed a new ship).
                new(new Regex(@"attack|are you sure", RegexOptions.IgnoreCase), (_, _) =>
                    waveSent || FederationPortWarned() ? "N" : "Y", MaxUses: 3),
                new(new Regex(@"How many fighters", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        if (waveSent)
                        {
                            return "0";
                        }
                        waveSent = true;
                        return fighters.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true,
                    MaxUses: 3),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[PortAttack] {fighters} fighter(s): {string.Join(" / ", lines.TakeLast(12))}\n");
        return lines;
    }

    public async Task<StealResult> StealProductAsync(
        string agentId,
        PlanetProduct product,
        int holds,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (holds < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(holds));
        }

        // Called right after a sale: give that sale's closing Command prompt a moment to be verified.
        for (int attempt = 0; attempt < 15 && !isAtCommandPrompt(); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        }
        EnsureAtCommandPromptFor($"Stealing {ProductName(product)}");
        DateTimeOffset stealStartedAt = DateTimeOffset.UtcNow;
        int? OnDock() => LLMSurvivingProxyAgent.Runtime.CorpPlaystyle.OnDock(
            (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= stealStartedAt).Select(line => line.Text), ProductName(product));
        // Mombot/pink-scripts send "p r* s t3 <holds>*": the port menu's hidden R, then Steal, then the product.
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Steal {ProductName(product)}",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "R"),
                // Rob credits or steal product: always steal.
                new(new Regex(@"\(S\)teal|steal product|Rob or Steal|\(R\)ob", RegexOptions.IgnoreCase), (_, _) => "S",
                    MaxUses: 2),
                // Which product: numbered (1/2/3) or lettered (F/O/E) lists.
                new(new Regex(LLMSurvivingProxyAgent.Runtime.CorpPlaystyle.StealProductPrompt, RegexOptions.IgnoreCase),
                    // Nothing on the dock, nothing to steal.
                    (match, _) => OnDock() is 0 ? "Q" : LLMSurvivingProxyAgent.Runtime.CorpPlaystyle.StealProductKey(match.Value, (int)product, ProductName(product)),
                    MaxUses: 2),
                new(new Regex(@"How many (?:holds|units|cargo holds)", RegexOptions.IgnoreCase),
                    (_, _) => Math.Min(holds, OnDock() ?? holds).ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true,
                    MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[Steal] {holds} {ProductName(product)}: {string.Join(" / ", lines.TakeLast(12))}\n");
        StealOutcome outcome =
            lines.Any(text => text.Contains("Success!", StringComparison.OrdinalIgnoreCase)) ? StealOutcome.Success
            : lines.Any(text => text.Contains("Busted!", StringComparison.OrdinalIgnoreCase)) ? StealOutcome.Busted
            : OnDock() is 0 || lines.Any(text => text.Contains("aren't that many", StringComparison.OrdinalIgnoreCase)) ? StealOutcome.NotEnoughProduct
            : StealOutcome.Unknown;
        return new StealResult(outcome, holds, lines);
    }

    public async Task<RobResult> RobPortAsync(string agentId, Func<long, long> amount, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        ArgumentNullException.ThrowIfNull(amount);
        EnsureAtCommandPromptFor("Robbing a port");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool robbing = false;
        long? asked = null;
        long? Shown() => LLMSurvivingProxyAgent.Runtime.CorpPlaystyle.PortCashShown(
            (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= startedAt).Select(line => line.Text));
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Robbing a port",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "R"),
                new(new Regex(@"\(R\)ob this port", RegexOptions.IgnoreCase), (_, use) =>
                {
                    robbing = use == 0;
                    return robbing ? "R" : "Q";
                }, MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3),
                // How much; the wording was never seen here, but it follows the line with the port's cash. Asked twice, it is left with 0.
                new(new Regex(@"\S"), (_, _) =>
                {
                    if (!robbing || Shown() is not { } cash)
                    {
                        return null;
                    }
                    asked = asked is null ? Math.Max(0, amount(cash)) : 0;
                    return asked.Value.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: 2)
            ],
            IsCommandPromptText,
            cancellationToken,
            settledLinesAsk: true).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Rob] {asked}: {string.Join(" / ", lines.TakeLast(12))}\n");
        StealOutcome outcome =
            lines.Any(text => text.Contains("Busted!", StringComparison.OrdinalIgnoreCase)) ? StealOutcome.Busted
            : lines.Any(text => text.Contains("Success!", StringComparison.OrdinalIgnoreCase)) ? StealOutcome.Success
            : StealOutcome.Unknown;
        return new RobResult(outcome, Shown(), asked ?? 0, lines);
    }

    private static readonly Regex SectorShipRow =
        new(@"^\s*(?<number>\d+)\s+(?<sector>\d+)\s+(?<rest>.+?)\s*$", RegexOptions.Compiled);

    private string? FindOwnedShipNumber(DateTimeOffset since, string shipNameOrType)
    {
        Match[] rows = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= since)
            .Select(line => SectorShipRow.Match(line.Text))
            .Where(match => match.Success)
            .ToArray();
        // A ship with no name (observed 2026-11-29: swap posts "XenonVark||") matches every row: tow it only when it is the
        // one ship listed, never the last of several corp ships parked at StarDock or home.
        if (string.IsNullOrWhiteSpace(shipNameOrType))
        {
            string[] numbers = rows.Select(match => match.Groups["number"].Value).Distinct().ToArray();
            return numbers.Length == 1 ? numbers[0] : null;
        }
        return rows
            .LastOrDefault(match =>
                                    (ShipNumberToken(shipNameOrType) is { } wanted
                                        ? match.Groups["number"].Value == wanted
                                        : ShipRowNames(match.Groups["rest"].Value, shipNameOrType)))
            ?.Groups["number"].Value;
    }

    /// <summary>"#22" names ship 22 of the fleet listing (names repeat: five ships were all "Galileo").</summary>
    private static string? ShipNumberToken(string shipNameOrType) =>
        shipNameOrType.Length > 1 && shipNameOrType[0] == '#' && shipNameOrType[1..].All(char.IsAsciiDigit)
            ? shipNameOrType[1..].TrimStart('0') is { Length: > 0 } digits ? digits : "0"
            : null;

    /// <summary>
    /// Ship lists print names in a 15-character column ("Meridian Spare 1" shows as "Meridian Spare "; observed
    /// 2026-11-27: a new spare was bought but never boarded or towed because its full name was never found).
    /// </summary>
    private static bool ShipRowNames(string row, string shipNameOrType) =>
        row.Contains(shipNameOrType, StringComparison.OrdinalIgnoreCase) ||
        shipNameOrType.Length > ShipListNameWidth &&
        row.Contains(shipNameOrType[..ShipListNameWidth], StringComparison.OrdinalIgnoreCase);

    private const int ShipListNameWidth = 15;

    // Transporter rows: "Ship  Sect Name  Fighters Shields Hops Type"; only a ship 0 hops away (this sector) is boarded,
    // so a ship left behind (a tow that dropped on reconnect) is never boarded from across the map by mistake.
    private static readonly Regex TransporterRow =
        new(@"^\s*(?<number>\d+)\s+(?<sector>\d+)\s+.+?\s(?<hops>\d+)\s+(?<type>[A-Za-z' ]+?)\s*$", RegexOptions.Compiled);

    // The transporter lists every owned ship within its range with a Hops column ("Your Soyuz Destroyer has a transport
    // range of 20 hops"); beaming works across that distance (user, 2026-11-28). The nearest matching ship is taken.
    private string? FindOwnedShipNumberHere(DateTimeOffset since, string shipNameOrType, int maxHops = 0) =>
        (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= since)
            .Select(line => (line.Text, Match: TransporterRow.Match(line.Text)))
            .Where(row => row.Match.Success &&
                int.TryParse(row.Match.Groups["hops"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int hops) &&
                hops <= maxHops &&
                (ShipNumberToken(shipNameOrType) is { } wanted
                    ? row.Match.Groups["number"].Value == wanted
                    : ShipRowNames(row.Text, shipNameOrType)))
            .OrderBy(row => int.Parse(row.Match.Groups["hops"].Value, CultureInfo.InvariantCulture))
            .Select(row => row.Match.Groups["number"].Value)
            .FirstOrDefault();

    // "<Sell an old Ship>" lists owned ships ("number sector name ... type"), then "Choose which ship to sell" (Saar_furb.ts).
    private static readonly Regex SellShipRow = new(@"^\s*(?<number>\d+)\s+(?<sector>\d+)\s+(?<rest>.+)$", RegexOptions.Compiled);

    public Task<IReadOnlyList<string>> SellEscapePodAsync(string agentId, int dockSector, CancellationToken cancellationToken = default) =>
        SellOwnedShipAsync(agentId, dockSector, "Escape Pod", cancellationToken);

    public async Task<IReadOnlyList<string>> SellOwnedShipAsync(string agentId, int dockSector, string shipNameOrType,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Selling a ship");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool podChosen = false;
        bool sellOpened = false;
        string? PodNumber() => (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= startedAt)
            .Select(line => SellShipRow.Match(line.Text))
            .Where(match => match.Success &&
                            match.Groups["sector"].Value == dockSector.ToString(CultureInfo.InvariantCulture) &&
                            (ShipNumberToken(shipNameOrType) is { } wanted
                                ? match.Groups["number"].Value == wanted
                                : ShipRowNames(match.Groups["rest"].Value, shipNameOrType)))
            .Select(match => match.Groups["number"].Value)
            .FirstOrDefault();
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Ship sale ({shipNameOrType})",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S", MaxUses: 1),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "S" : "Q", MaxUses: 3, SettleFirst: true),
                new(new Regex(@"<Shipyards> Your option", RegexOptions.IgnoreCase), (_, use) =>
                {
                    if (use == 0)
                    {
                        sellOpened = true;
                        return "S";
                    }
                    return "Q";
                }, MaxUses: 3),
                new(new Regex(@"Choose which ship to sell", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (PodNumber() is { } number)
                    {
                        podChosen = true;
                        return number;
                    }
                    return "Q";
                }, AppendEnter: true, MaxUses: 1),
                // Confirm only the sale of the pod chosen above; any other question is declined. The offer ends in
                // "Trade-in  Value : 18,899" then "Still interested ?" (observed 2026-11-28 19:58), with no (Y/N).
                new(new Regex(@"\(Y/N\)|\[Y/N\]|Still interested", RegexOptions.IgnoreCase), (_, _) => podChosen && sellOpened ? "Y" : "N", MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[ShipSale] {shipNameOrType}: {string.Join(" / ", lines.TakeLast(8))}" + "\n");
        return lines;
    }

    // The registrar (observed 2026-11-28): "<R> Change Ship Registration", then "That'll be 10,000 creds to process a
    // different ship name." and "Still interested?". The name is asked like a new ship's ("What do you want to name this
    // ship? (30 chars)"); any other question is declined and the dialog backs out.
    // Only a question for the name, never the clerk's fee line ("That'll be 10,000 creds to process a different ship name."):
    // matched on 2026-11-29 03:16, the name was typed into "Still interested?" and the shipyard menu (E opened the catalog).
    private static readonly Regex ShipNamePrompt = new(
        @"What do you want to name|name (?:this|your|the) ship\s*\?|(?:enter|type) (?:the |a |your )?(?:new )?(?:ship'?s? )?name|new (?:ship )?name\s*[?:]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<IReadOnlyList<string>> RenameShipAsync(string agentId, string newName, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        string name = new string(newName.Where(character => character is >= ' ' and <= '~').ToArray()).Trim();
        if (name.Length is 0 or > 30)
        {
            throw new ArgumentOutOfRangeException(nameof(newName));
        }
        EnsureAtCommandPromptFor("Renaming the ship");
        bool registrarOpened = false;
        bool nameSent = false;
        bool stillAnswered = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Ship registration ({name})",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S", MaxUses: 1),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "S" : "Q", MaxUses: 3, SettleFirst: true),
                new(new Regex(@"<Shipyards> Your option", RegexOptions.IgnoreCase), (_, use) =>
                {
                    if (use == 0)
                    {
                        registrarOpened = true;
                        return "R";
                    }
                    return "Q";
                }, MaxUses: 3),
                new(ShipNamePrompt, (_, _) =>
                {
                    if (!registrarOpened || nameSent)
                    {
                        return string.Empty;
                    }
                    nameSent = true;
                    return name;
                }, AppendEnter: true, FromServerLine: true, MaxUses: 2),
                // The registrar asks in quotes ('"Still interested?" ', observed 2026-11-29 04:24), which the prompt reader
                // does not take for a question: matched as a line. Yes pays the fee.
                new(new Regex(@"Still interested", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!registrarOpened || stillAnswered)
                    {
                        return PlanetDialogSkip;
                    }
                    stillAnswered = true;
                    return PlanetDialogKeyOnly + "Y";
                }, FromServerLine: true, MaxUses: 3),
                // The clerk reads the name back (observed 2026-11-29 05:01): "MC Lander 1 is what you want?" - yes for ours.
                // Only the question itself: its echo ("... is what you want? Yes") would send a stray Y to the shipyard menu,
                // which answers unknown keys with "You can't seem to find anyone to talk to." (observed 2026-11-29 05:22).
                new(new Regex(@"is what you want\?\s*$", RegexOptions.IgnoreCase), (match, _) =>
                    nameSent ? PlanetDialogKeyOnly + "Y" : PlanetDialogKeyOnly + "N", FromServerLine: true, MaxUses: 1),
                // A confirmation after the name is accepted; anything else declines.
                new(new Regex(@"\(Y/N\)|\[Y/N\]|correct\?|Is this", RegexOptions.IgnoreCase),
                    (_, use) => registrarOpened && nameSent && use < 2 ? "Y" : "N", MaxUses: 4),
                // After yes, the clerk's next question takes the name, quoted or not (its exact words are not known yet).
                new(new Regex(@"\?""?\s*$|:""?\s*$"), (_, _) =>
                {
                    if (!stillAnswered || nameSent)
                    {
                        return null;
                    }
                    nameSent = true;
                    return name;
                }, AppendEnter: true, FromServerLine: true, MaxUses: 1),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[ShipRename] {name} (name sent={nameSent}): {string.Join(" / ", lines.TakeLast(12))}" + "\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> TransportToShipAsync(
        string agentId,
        string shipNameOrType,
        CancellationToken cancellationToken = default,
        int maxHops = 0)
    {
        ValidateAgentId(agentId);
        await EnsureAtCommandPromptSoonAsync("Transporting to another ship", cancellationToken).ConfigureAwait(false);
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool shipChosen = false;
        bool quitSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Ship transport",
            "X",
            false,
            [
                // The transporter lists ships again after a beam; the second time, exit it. Once Q is sent, a reprint of the
                // question (a radio or landing message as Q goes out) is waited out: the pending Q answers it, and a second
                // Q reaches the Command prompt as "quit the game" (observed 2026-12-05 00:03:34: "Vorathion lifts off from
                // Farm 2" reprinted the question after the beam into the captured Keldon; the dialog stopped there, the
                // inventory never beamed back, and VORTEXCLIMB flew the empty Keldon for over an hour).
                new(new Regex(@"(?:Choose|Which) ship|ship .*transport|transport .*ship|beam", RegexOptions.IgnoreCase),
                    (_, use) =>
                    {
                        shipChosen = true;
                        if (quitSent)
                        {
                            return PlanetDialogSkip;
                        }
                        string answer = use == 0 ? FindOwnedShipNumberHere(startedAt, shipNameOrType, maxHops) ?? "Q" : "Q";
                        quitSent = answer == "Q";
                        return answer;
                    },
                    AppendEnter: true,
                    MaxUses: 6),
                new(new Regex(@"\(Y/N\)|\[Y/N\]", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 2),
                new(new Regex(@"password", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true),
                // The FedSpace repossession warning ends in a pause.
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            // A radio message reprints the Command prompt as X is sent; that is not the end of the transport (observed
            // 2026-11-29 19:29:02: 03's swap ended before the ship list appeared, no ship was chosen, and the swap was
            // called off with 3.75M aboard). Done once a ship was chosen, or when no transporter opened at all.
            // With no other ship the game says so and returns to the Command prompt at once (2026-12-17: a new corp's members
            // failed here on every try and never reached the shipyard to buy their ordered hull).
            prompt => IsCommandPromptText(prompt) &&
                      (shipChosen || DateTimeOffset.UtcNow - startedAt > TimeSpan.FromSeconds(5) ||
                       (getRecentServerLines?.Invoke() ?? []).Any(line => line.Timestamp >= startedAt &&
                           line.Text.Contains("You do not own any other ships", StringComparison.OrdinalIgnoreCase))),
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<string>> BuyEmporiumEquipmentAsync(
        string agentId,
        char itemKey,
        CancellationToken cancellationToken = default,
        int quantity = 1)
    {
        ValidateAgentId(agentId);
        // '?' is a read-only capture: it opens the Hardware Emporium, reads the menu the game prints and leaves with Q,
        // buying nothing (2026-12-06: the live item letters for beacons, ether probes, cloaks, mines and disruptors are
        // not yet confirmed).
        // E is the SubSpace Ether Probe (menu letter confirmed 2026-12-06; its quantity prompt is captured on first use).
        if (itemKey is not ('R' or 'D' or 'F' or 'Y' or 'W' or 'E' or '?'))
        {
            throw new ArgumentOutOfRangeException(nameof(itemKey));
        }
        // D is the Density scanner: the same Long Range Scanners menu item, answered D instead of H.
        char menuKey = itemKey == 'D' ? 'R' : itemKey;

        EnsureAtCommandPromptFor("A Hardware Emporium purchase");
        bool emporiumVisited = false;
        bool itemAnswered = false;
        DateTimeOffset itemAskedAt = DateTimeOffset.MaxValue;
        bool EmporiumReplied() => (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= itemAskedAt)
            .Any(line => Regex.IsMatch(line.Text, @"^\s*You have [\d,]+ credits\.", RegexOptions.IgnoreCase));
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Emporium item {itemKey} purchase",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S"),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase),
                    (_, use) => use == 0 ? "H" : "Q",
                    MaxUses: 2, SettleFirst: true),
                new(new Regex(@"<Hardware Emporium> So what are you looking for", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        if (!emporiumVisited)
                        {
                            emporiumVisited = true;
                            itemAskedAt = DateTimeOffset.UtcNow;
                            return itemKey == '?' ? "?" : menuKey.ToString();
                        }
                        if (itemKey == '?')
                        {
                            return "Q"; // capture only: leave the Emporium once the menu has been read
                        }
                        // A radio message reprints the menu before the item's question (observed 2026-11-29 11:01: the Q
                        // meant for afterwards answered "Which would you like? (H/D/Quit)", and the scanner was never
                        // bought). Wait for the question first.
                        // An item with no question ("Sorry, your ship is not equipped for a TransWarp Drive!") ends with
                        // "You have N credits." just before the menu: that is done, not a reprint.
                        return itemAnswered || EmporiumReplied() ? "Q" : PlanetDialogSkip;
                    },
                    MaxUses: 4),
                // The menu listing's heading, caught unterminated: not a question (corp-a's CEO, 2026-12-23 00:26, stopped at
                // "The Emporium Daily Specials:" on a '?' capture).
                new(new Regex(@"Emporium Daily Specials", RegexOptions.IgnoreCase), (_, _) => PlanetDialogSkip, MaxUses: 6),
                // Long-range scanners: the Holographic one, or the Density one when asked for (D).
                new(new Regex(@"Which would you like\? \(H/D/Quit\)", RegexOptions.IgnoreCase), (_, _) =>
                {
                    itemAnswered = true;
                    return itemKey == 'D' ? "D" : "H";
                }),
                // TransWarp drives: Type 2 jumps with a ship in tow.
                new(new Regex(@"Which would you like\? \(1/2/U/Quit\)", RegexOptions.IgnoreCase), (_, _) =>
                {
                    itemAnswered = true;
                    return "2";
                }),
                // Ether probes are bought in quantity (6,000 each, at most 25): ten at a time for the capture pilot's target vetting.
                new(new Regex(@"how many.*\?", RegexOptions.IgnoreCase), (_, _) =>
                {
                    itemAnswered = true;
                    return itemKey == 'E' ? Math.Clamp(quantity, 1, 25).ToString(System.Globalization.CultureInfo.InvariantCulture) : "1";
                }, AppendEnter: true, MaxUses: 2),
                new(new Regex(@"interested\?|\(Y/N\)", RegexOptions.IgnoreCase), (_, _) =>
                {
                    itemAnswered = true;
                    return "Y";
                })
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    /// <summary>
    /// Launches an ether probe (E) at the Command prompt and captures what the game prints. The destination prompt is
    /// answered with the sector; any other prompt stops the dialog with its text (the first live use confirms the screens).
    /// </summary>
    public async Task<IReadOnlyList<string>> LaunchEtherProbeAsync(
        string agentId,
        int targetSector,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("An ether probe launch");
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Ether probe launch",
            "E",
            false,
            [
                new(new Regex(@"destination|which sector|what sector|to sector|sector number|probe.*\?", RegexOptions.IgnoreCase),
                    (_, _) => targetSector.ToString(CultureInfo.InvariantCulture), AppendEnter: true),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 40)
            ],
            IsMainCommandPromptText,
            cancellationToken,
            TimeSpan.FromSeconds(90)).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    private static readonly Regex FighterPoolLine =
        new(@"You have\s+(?<available>[\d,]+)\s+fighters available", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FighterSupportLine =
        new(@"Your ship can support up to\s+(?<max>[\d,]+)\s+Fighters", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Answers a fighter deployment question left open with the count the sector had, then its two follow-up questions.</summary>
    private async Task LeaveFightersAsTheyAreAsync(CancellationToken cancellationToken)
    {
        MtcServerPrompt? latest = GetRecentPromptObservations().OrderByDescending(prompt => prompt.Timestamp).FirstOrDefault();
        if (latest is null || !TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latest.Text, out string surface) ||
            !string.Equals(surface, "FighterDeployQuantity", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Did not answer the fighter deployment: the latest live prompt is not that question.");
        }
        string[] lines = (getRecentServerLines?.Invoke() ?? []).OrderBy(line => line.Timestamp).Select(line => line.Text).ToArray();
        int available = lines.Select(line => FighterPoolLine.Match(line)).Where(match => match.Success)
            .Select(match => ParseCombatNumber(match.Groups["available"].Value) ?? 0).LastOrDefault();
        int keep = StalledPrompts.FightersToLeave(lines, available);
        TWXProxy.Core.GlobalModules.DebugLog($"[FighterDeployQuantity] leaving {keep} of {available} fighters in the sector, as it was.\n");
        await RunPlanetDialogAsync("Open fighter deployment", keep.ToString(CultureInfo.InvariantCulture), true,
            [
                new(new Regex(@"\(C\)orporate|Corporate or Personal", RegexOptions.IgnoreCase), (_, _) => "C", FromServerLine: true),
                new(new Regex(@"\(D\)efensive|Offensive or|\(T\)oll", RegexOptions.IgnoreCase), (_, _) => "D", FromServerLine: true)
            ],
            IsMainCommandPromptText, cancellationToken, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
    }

    public async Task<int> SetSectorFightersAsync(
        string agentId,
        int keepInSector,
        bool depositAll,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (keepInSector < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keepInSector));
        }

        EnsureAtCommandPromptFor("Moving fighters between ship and sector");
        EnsureFightersAllowedHere();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        int defending = -1;
        bool lastQuestionAnswered = false;
        int? Latest(Regex regex, string group) =>
            (getRecentServerLines?.Invoke() ?? [])
                .Where(line => line.Timestamp >= startedAt)
                .Select(line => regex.Match(line.Text))
                .Where(match => match.Success)
                .Select(match => ParseCombatNumber(match.Groups[group].Value))
                .LastOrDefault();
        await RunPlanetDialogAsync(
            "Fighter pool",
            "F",
            false,
            [
                new(new Regex(@"How many fighters do you want defending this sector", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        if (Latest(FighterPoolLine, "available") is not { } available)
                        {
                            return null;
                        }
                        int shipMax = Latest(FighterSupportLine, "max") ?? available;
                        defending = depositAll ? available : Math.Max(keepInSector, available - shipMax);
                        lastQuestionAnswered = defending == 0;
                        return defending.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true,
                    FromServerLine: true),
                new(new Regex(@"\(C\)orporate|Corporate or Personal", RegexOptions.IgnoreCase), (_, _) => "C", FromServerLine: true),
                new(new Regex(@"\(D\)efensive|Offensive or|\(T\)oll", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        lastQuestionAnswered = true;
                        return "D";
                    },
                    FromServerLine: true),
                // Ships coming and going reprint the Command prompt over the questions. Taken for the end, it left the first one open
                // and reported -1 fighters (corp-a 02, 2026-12-26 15:15).
                new(new Regex(@"^\s*Command \[TL="), (_, _) => PlanetDialogSkip, MaxUses: 500)
            ],
            prompt => lastQuestionAnswered && IsCommandPromptText(prompt),
            cancellationToken,
            TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        return defending;
    }

    /// <summary>
    /// Reads a menu's help, read-only: "?" at the Command prompt (or the planet prompt), or a sub-menu key ("C" Computer, "T"
    /// Corporate, "C" Citadel from a planet) answered with "?" and then left with "Q" until the parent prompt is back.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReadMenuHelpAsync(string agentId, string openKey, bool fromPlanet,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (!fromPlanet)
        {
            EnsureAtCommandPromptFor("Reading a menu");
        }
        Func<MtcServerPrompt, bool> back = fromPlanet
            ? prompt => PlanetCommandPrompt.IsMatch(prompt.Text)
            : IsMainCommandPromptText;
        bool helpOnly = openKey == "?";
        bool helpSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Menu help ({openKey})",
            openKey,
            false,
            helpOnly
                ? []
                :
                [
                    // The sub-menu's own complete prompt ("Computer command [TL=...] (?=Help)?"): "?" once for its help, then
                    // one "Q" back out. A partial line ("Computer command [TL") is never answered: a second "Q" reached the
                    // main Command prompt and asked to quit the game (observed 2026-12-02 06:57, declined by the guard).
                    new(new Regex(@"(?:Corporate|Computer|Planet|Citadel)\s+command.*\(\?=help\)", RegexOptions.IgnoreCase), (_, use) =>
                    {
                        if (use == 0)
                        {
                            helpSent = true;
                            return "?";
                        }
                        return "Q";
                    }, MaxUses: 2, SettleFirst: true),
                    new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 10),
                    // "C" on a planet without a citadel offers to build one: a menu read never does (corp-a's member 02 on Farm 1
                    // left the offer open, and the planet leave after it timed out, 2026-12-23 06:37).
                    new(new Regex(@"Do you wish to construct one\?", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 1)
                ],
            prompt => (helpOnly || helpSent) && back(prompt),
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    /// <summary>The Corporate menu's planet list: "T", then "L" at the Corporate prompt, Enter at every pause, one "Q" back out.</summary>
    public async Task<IReadOnlyList<string>> ReadCorporatePlanetsAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Listing the corporate planets");
        bool listSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Corporate planets",
            "T",
            false,
            [
                new(new Regex(@"Corporate\s+command.*\(\?=help\)", RegexOptions.IgnoreCase), (_, use) =>
                {
                    if (use == 0)
                    {
                        listSent = true;
                        return "L";
                    }
                    return "Q";
                }, MaxUses: 6),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 20)
            ],
            prompt => listSent && IsMainCommandPromptText(prompt),
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    /// <summary>The game's instructions: "Z" then "Y" at the Command prompt, Enter at every pause until the prompt is back.</summary>
    public async Task<IReadOnlyList<string>> ReadGameInstructionsAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Reading the game instructions");
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Game instructions",
            "Z",
            false,
            [
                // The first question after Z is answered Y; afterwards only the pauses get an Enter.
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 400),
                new(new Regex(@"\?\s*$|:\s*$", RegexOptions.IgnoreCase), (_, _) => "Y", AppendEnter: false, MaxUses: 1)
            ],
            IsMainCommandPromptText,
            cancellationToken,
            TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<string>> ReadCurrentShipSpecsAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Scanning the current ship");
        bool scanned = false;
        bool quitSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Current ship scan",
            "C",
            false,
            [
                // Computer: ";" scans the ship flown (user, 2026-12-05); then one Q back out. A reprinted prompt after the Q is
                // waited out: a second Q at the main Command prompt quits the game. Only the complete prompt is answered; a
                // partial copy ("Computer command [TL") falls to the display skip below.
                new(new Regex(@"Computer command.*\(\?=help\)", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!scanned)
                    {
                        scanned = true;
                        return ";";
                    }
                    if (quitSent)
                    {
                        return PlanetDialogSkip;
                    }
                    quitSent = true;
                    return "Q";
                }, MaxUses: 4),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4),
                // The sheet's "Maximum Holds:"-style labels look like questions; they are only display.
                new(new Regex(@".", RegexOptions.IgnoreCase), (_, _) => PlanetDialogSkip, MaxUses: 60)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<string>> MakeShipCorporateAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Making the ship corporate");
        // Computer, <O> Change Ship Settings: "Enter a new password (up to 10 chars) :" (blank keeps none), then
        // "Should this be a (C)orporate ship or (P)ersonal ship?" (user, 2026-12-02).
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Ship made corporate",
            "C",
            false,
            [
                new(new Regex(@"Computer command", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "O" : "Q", MaxUses: 2),
                new(new Regex(@"Enter a new password", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 1),
                new(new Regex(@"\(C\)orporate ship or \(P\)ersonal ship", RegexOptions.IgnoreCase), (_, _) => "C", MaxUses: 1)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<string>> ReleaseTowAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Releasing the tow");
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Tow release",
            "W",
            false,
            [
                // While towing, W offers to let go of the towed ship.
                // While towing, W simply prints "You shut off your Tractor Beam."; only a real question is answered.
                new(new Regex(@"(?:release|disengage|let go|stop towing).*\?", RegexOptions.IgnoreCase), (_, _) => "Y"),
                // If no tow is active the game starts a new tow instead; back out of that.
                new(new Regex(@"tow a manned ship", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"Choose which ship to tow|Which ship do you want to tow", RegexOptions.IgnoreCase), (_, _) => "Q",
                    AppendEnter: true)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    /// <summary>Gives the prompt three seconds: a corp menu or a message may just have closed (corp-f's 02, 2026-12-28 08:58:49).</summary>
    private async Task WaitForCommandPromptAsync(CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 15 && !isAtCommandPrompt(); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<string>> ClearCargoHoldsAsync(
        string agentId,
        bool jettisonRemainder,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        await WaitForCommandPromptAsync(cancellationToken).ConfigureAwait(false);
        EnsureAtCommandPromptFor("Clearing the cargo holds");
        using IDisposable haggleSuspended = SuspendNativeHaggleForDialog("Clearing the cargo holds");
        var lines = new List<string>();
        PlanetDialogResult sold = await RunPlanetDialogAsync(
            "Selling cargo for colonist room",
            "P",
            false,
            [
                // A special port shows its menu again after the trade: leave it the second time (observed 2026-11-26:
                // the jettison that followed met "Enter your choice [T] ?" instead of the Command prompt).
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "T" : "Q", MaxUses: 2),
                // A Class 0 port has no cargo market: leave its fighters/shields/holds menu (the jettison clears the holds).
                new(new Regex(@"Which item do you wish to buy\?", RegexOptions.IgnoreCase), (_, _) => "Q", MaxUses: 2),
                new(new Regex(@"How many holds of .+ do you want to sell \[(?<n>[\d,]+)\]", RegexOptions.IgnoreCase),
                    (match, _) => match.Groups["n"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                    AppendEnter: true, MaxUses: 3),
                new(new Regex(@"How many holds of .+ do you want to buy \[", RegexOptions.IgnoreCase),
                    (_, _) => "0", AppendEnter: true, MaxUses: 3),
                // Take the port's price: the point is room for colonists, not the last few credits.
                new(new Regex(@"Your offer \[", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 6)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        lines.AddRange(sold.Lines.Select(line => line.Text.TrimEnd()));
        if (jettisonRemainder)
        {
            PlanetDialogResult jettisoned = await RunPlanetDialogAsync(
                "Jettisoning cargo",
                "J",
                false,
                [
                    new(new Regex(@"jettison all cargo", RegexOptions.IgnoreCase), (_, _) => "Y"),
                    new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "Q", MaxUses: 2)
                ],
                IsCommandPromptText,
                cancellationToken).ConfigureAwait(false);
            lines.AddRange(jettisoned.Lines.Select(line => line.Text.TrimEnd()));
        }
        return lines.Where(text => text.Length > 0).ToArray();
    }

    public PlanetCargoCounts GetPlanetCargo(string agentId)
    {
        ValidateAgentId(agentId);
        int? genesis = null;
        int? detonators = null;
        int? colonists = null;
        DateTimeOffset? observedAt = null;
        DateTimeOffset oldest = DateTimeOffset.UtcNow.AddMinutes(-5);
        foreach (MtcServerPrompt line in (getRecentServerLines?.Invoke() ?? []).Reverse())
        {
            if (line.Timestamp < oldest || genesis is not null && detonators is not null && colonists is not null)
            {
                break;
            }

            if (genesis is null && ParseQuickStat(QuickStatsGenesisCount, line.Text) is { } genesisCount)
            {
                genesis = genesisCount;
                observedAt ??= line.Timestamp;
            }
            if (detonators is null && ParseQuickStat(QuickStatsDetonatorCount, line.Text) is { } detonatorCount)
            {
                detonators = detonatorCount;
                observedAt ??= line.Timestamp;
            }
            if (line.Text.Contains("Equ", StringComparison.Ordinal))
            {
                colonists ??= ParseQuickStat(QuickStatsColonistCount, line.Text);
            }
        }

        return new PlanetCargoCounts(genesis, detonators, colonists, observedAt);

        static int? ParseQuickStat(Regex regex, string text) =>
            regex.Match(text) is { Success: true } match &&
            int.TryParse(match.Groups["n"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                ? value
                : null;
    }

    public async Task<int> BuyStarDockHardwareAsync(
        string agentId,
        StarDockHardware item,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("A StarDock hardware purchase");
        string key = item == StarDockHardware.GenesisTorpedo ? "T" : "A";
        string itemPattern = item == StarDockHardware.GenesisTorpedo ? "Genesis Torpedoes" : "Atomic Detonators";
        int bought = 0;
        bool emporiumVisited = false;
        await RunPlanetDialogAsync(
            $"{itemPattern} purchase",
            "P",
            false,
            [
                // Port menu at StarDock: land on the StarDock itself.
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S"),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase),
                    (_, _) => emporiumVisited ? "Q" : "H", MaxUses: 2, SettleFirst: true),
                new(new Regex(@"<Hardware Emporium> So what are you looking for", RegexOptions.IgnoreCase),
                    (_, use) =>
                    {
                        if (use == 0)
                        {
                            emporiumVisited = true;
                            return key;
                        }
                        return "Q";
                    },
                    MaxUses: 2),
                new(new Regex($@"How many {itemPattern} do you want \(Max (?<max>\d+)\)", RegexOptions.IgnoreCase),
                    (match, _) =>
                    {
                        int max = int.Parse(match.Groups["max"].Value, CultureInfo.InvariantCulture);
                        bought = Math.Clamp(quantity, 0, max);
                        return bought.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return bought;
    }

    public async Task<char?> LaunchGenesisTorpedoAsync(
        string agentId,
        string planetName,
        bool corporate,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (string.IsNullOrWhiteSpace(planetName) || planetName.Length > 30 ||
            planetName.Any(character => character is < ' ' or > '~'))
        {
            throw new ArgumentException("The planet name must be 1-30 printable ASCII characters.", nameof(planetName));
        }

        EnsureAtCommandPromptFor("Launching a Genesis torpedo");
        char? createdClass = null;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Genesis torpedo launch",
            "U",
            false,
            [
                // "WARNING! It is potentially hazardous to place more than 5 planets in one sector. Do you wish to abort?"
                // (user, 2026-11-29: 04 was about to fire one too many). Always abort.
                new(new Regex(@"Do you wish to abort\?", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 1, FromServerLine: true),
                new(new Regex(@"What do you want to name this planet\? \(Class (?<letter>[A-Z])", RegexOptions.IgnoreCase),
                    (match, _) =>
                    {
                        createdClass = match.Groups["letter"].Value[0];
                        return planetName;
                    },
                    AppendEnter: true,
                    FromServerLine: true),
                // The name's input box is drawn just after the question, often once the name has gone out: not a question of its
                // own (corp-a's CEO stood 65 s at the next prompt, 2026-12-26 15:06).
                new(new Regex(@"^\s*\[-+\]\s*$"), (_, _) => PlanetDialogSkip, MaxUses: 6),
                new(new Regex(@"name", RegexOptions.IgnoreCase), (_, _) => planetName, AppendEnter: true),
                new(new Regex(@"\(C\)orporate|Corporate or Personal|\(P\)ersonal", RegexOptions.IgnoreCase),
                    (_, _) => corporate ? "C" : "P",
                    FromServerLine: true),
                new(new Regex(@"\(Y/N\)|\[Y/N\]|\(Y\)es|launch", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 2)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        if (result.Lines.Any(line =>
                line.Text.Contains("don't have any Genesis", StringComparison.OrdinalIgnoreCase) ||
                line.Text.Contains("not allowed", StringComparison.OrdinalIgnoreCase) ||
                line.Text.Contains("potentially hazardous to place more than", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("The Genesis torpedo was not launched: " +
                string.Join(" / ", LLMSurvivingProxyAgent.Core.ServerDataLines.LastOfReply(result.Lines.Select(line => line.Text), 4)));
        }

        return createdClass;
    }

    private static readonly Regex PlanetListingLine =
        new(@"<\s*(?<number>\d+)\s*>\s*(?<name>.+?)\s*$", RegexOptions.Compiled);
    private static readonly Regex PlanetHeaderLine =
        new(@"Planet #(?<number>\d+) in sector (?<sector>\d+): (?<name>.+?)\s*$", RegexOptions.Compiled);
    private static readonly Regex PlanetClassLine =
        new(@"^\s*Class (?<letter>[A-Z])(?:-\w+)?, (?<name>.+?)\s*$", RegexOptions.Compiled);
    private static readonly Regex PlanetProductionLine = new(
        @"^\s*(?<item>Fuel Ore|Organics|Equipment)\s+(?<colonists>[\d,]+|N/A)\s+(?<per>[\d,]+|N/A)\s+(?<daily>[\d,]+|N/A)\s+(?<amount>[\d,]+|N/A)\s+(?<ship>[\d,]+|N/A)\s+(?<maximum>[\d,]+|N/A)",
        RegexOptions.Compiled);

    private static int? FindPlanetNumber(IEnumerable<MtcServerPrompt> lines, string planetName)
    {
        // An exact name first: "Farm 2" is also the start of "Farm 22199-5", and the last row won (2026-12-08 03:18: the planet trade
        // negotiated with and left its Fuel Ore on planet #382 instead of Farm 2).
        MtcServerPrompt[] all = lines.ToArray();
        foreach (MtcServerPrompt line in all.Reverse())
        {
            Match exact = PlanetListingLine.Match(line.Text);
            if (exact.Success && string.Equals(exact.Groups["name"].Value.Trim(), planetName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return int.Parse(exact.Groups["number"].Value, CultureInfo.InvariantCulture);
            }
        }
        foreach (MtcServerPrompt line in all.Reverse())
        {
            Match match = PlanetListingLine.Match(line.Text);
            // A prefix counts only at a word edge: with Farm 2 away at a port, "Farm 2" also began "Farm 22199-5" (#382, at home), the
            // landing took that planet, and the hourly survey filed it as Farm 2 (04:24, 2026-12-08: "Farm 2 is planet #382, not #9").
            if (match.Success && match.Groups["name"].Value.Trim() is { } listed &&
                listed.StartsWith(planetName, StringComparison.OrdinalIgnoreCase) &&
                (listed.Length == planetName.Length || !char.IsLetterOrDigit(listed[planetName.Length])))
            {
                return int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    public Task<PlanetReport> LandOnPlanetAsync(
        string agentId,
        string planetName,
        CancellationToken cancellationToken = default) =>
        LandOnPlanetCoreAsync(agentId, planetName, null, cancellationToken);

    public Task<PlanetReport> LandOnListedPlanetAsync(
        string agentId, string planetName, int planetNumber, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(planetNumber);
        return LandOnPlanetCoreAsync(agentId, planetName, planetNumber, cancellationToken);
    }

    private bool NoPlanetsAnswered(DateTimeOffset since) =>
        (getRecentServerLines?.Invoke() ?? []).Any(line => line.Timestamp >= since && PlanetLanding.SaysNoPlanets(line.Text));

    private async Task<PlanetReport> LandOnPlanetCoreAsync(
        string agentId, string planetName, int? expectedNumber, CancellationToken cancellationToken)
    {
        ValidateAgentId(agentId);
        await EnsureAtCommandPromptForAsync("Landing on a planet", cancellationToken).ConfigureAwait(false);
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string landingListSeen = string.Empty;
        bool notListed = false;
        bool noPlanets = false;
        PlanetDialogResult result;
        try
        {
        result = await RunPlanetDialogAsync(
            $"Landing on {planetName}",
            "L",
            false,
            [
                new(new Regex(@"Land on which planet", RegexOptions.IgnoreCase), (_, _) =>
                    {
                        MtcServerPrompt[] listed = (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= startedAt).ToArray();
                        int? choice = expectedNumber is { } expected
                            ? listed.Any(line => PlanetListingLine.Match(line.Text) is { Success: true } row &&
                                int.TryParse(row.Groups["number"].Value, out int id) && id == expected) ? expected : null
                            : FindPlanetNumber(listed, planetName);
                        if (choice is { } number)
                        {
                            return number.ToString(CultureInfo.InvariantCulture);
                        }
                        // What the list did show goes into the failure, so a planet the bot cannot find can be told from a list it cannot read.
                        landingListSeen = $"{listed.Length} lines since the landing began: " + string.Join(" / ", listed.Select(line => line.Text.Trim())
                            .Where(text => text.StartsWith('<')).Select(text => text.Length > 40 ? text[..40] : text).Take(40));
                        TWXProxy.Core.GlobalModules.DebugLog(
                            $"[Planet] {planetName} is not in the landing list: {string.Join(" / ", listed.Select(line => line.Text.Trim()).Where(text => text.Length > 0).TakeLast(12))}\n");
                        // Abort now: an unanswered list waited out the 90 s timeout, and the Command prompt after the timeout's
                        // Q did not end the dialog either, 183 s in all (corp-a's CEO, 2026-12-22 12:06-12:09).
                        notListed = true;
                        return "Q";
                    },
                    AppendEnter: true, MaxUses: 1)
            ],
            // A home without planets answers the L at the Command prompt. Waited for, each landing took the full 90 s: corp-d's 02 and 03 sat
            // 270 s in one pickup of farm fighters (2026-12-27 08:49-08:54).
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text) ||
                      (IsCommandPromptText(prompt) && (notListed || (noPlanets = NoPlanetsAnswered(startedAt)))),
            cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException failed) when (landingListSeen.Length > 0)
        {
            throw new InvalidDataException($"{failed.Message} Planets listed: {landingListSeen}", failed);
        }
        if (notListed)
        {
            throw new InvalidDataException($"{planetName} is not in the landing list. Planets listed: {landingListSeen}");
        }
        if (noPlanets)
        {
            throw new InvalidDataException(PlanetLanding.NoPlanetsFailure(planetName));
        }
        return ParsePlanetReport(result.Lines)
            ?? throw new InvalidDataException($"Landed on {planetName}, but its planet display could not be read.");
    }

    private static readonly Regex PlanetDefenseFightersLine =
        new(@"\bFighters\b\D{0,12}(?<n>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanetFightOptionPrompt =
        new(@"Option\?\s*\(A,|Choose your action, Captain", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Lands on a rival's planet by name and fights its defenders (the macro guide's "l, planet, a, wave" burst, answered
    /// prompt by prompt): a wave at the combat-wave prompt, A at the option list while our fighters stay at least
    /// <paramref name="minRatio"/> times theirs, R (retreat) when they do not, N to any other question. Written from the script
    /// archive and the alien fights; the prompts a hostile planet really shows are to be confirmed in play.
    /// </summary>
    public async Task<PlanetAssaultResult> AssaultPlanetAsync(
        string agentId, string planetName, int maxWave, double minRatio, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Assaulting a planet");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        int sent = 0;
        int? oursLeft = null;
        int? theirsLast = null;
        bool retreated = false;
        bool waveRefused = false;
        var order = new SectorAssaultOrder(0, Math.Max(1, maxWave), Math.Max(1.0, minRatio), DateTimeOffset.MaxValue);
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Assault on {planetName}",
            "L",
            false,
            [
                new(new Regex(@"Land on which planet", RegexOptions.IgnoreCase), (_, _) =>
                    {
                        MtcServerPrompt[] listed = (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= startedAt).ToArray();
                        return FindPlanetNumber(listed, planetName) is { } number ? number.ToString(CultureInfo.InvariantCulture) : null;
                    },
                    AppendEnter: true),
                new(CombatWavePrompt, (match, _) =>
                    {
                        int shownMax = ParseCombatNumber(match.Groups["max"].Value) ?? maxWave;
                        if (LatestFighterOdds(startedAt) is { } odds)
                        {
                            (oursLeft, theirsLast) = ((int)Math.Min(odds.Ours, int.MaxValue), (int)Math.Min(odds.Theirs, int.MaxValue));
                        }
                        // Odds too poor or never shown: send nothing, and retreat at the option list.
                        int wave = waveRefused ? 0 : FighterAssault.PlanetWave(order, oursLeft, theirsLast, shownMax);
                        if (wave == 0)
                        {
                            waveRefused = true;
                            retreated = true;
                        }
                        sent += wave;
                        return wave.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true, MaxUses: 8),
                new(PlanetFightOptionPrompt, (_, _) =>
                    {
                        if (waveRefused)
                        {
                            return "R";
                        }
                        if (LatestFighterOdds(startedAt) is { } odds)
                        {
                            (oursLeft, theirsLast) = ((int)Math.Min(odds.Ours, int.MaxValue), (int)Math.Min(odds.Theirs, int.MaxValue));
                            if (FighterAssault.Wave(order, odds.Ours, odds.Theirs) is null)
                            {
                                retreated = true;
                                return "R";
                            }
                        }
                        return "A";
                    },
                    MaxUses: 8),
                // The Planet Scanner shows the planet's defenses and offers to abort the landing: abort when they are too strong.
                new(new Regex(@"abort", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        int? defenders = (getRecentServerLines?.Invoke() ?? [])
                            .Where(line => line.Timestamp >= startedAt)
                            .Select(line => PlanetDefenseFightersLine.Match(line.Text))
                            .Where(match => match.Success)
                            .Select(match => ParseCombatNumber(match.Groups["n"].Value))
                            .LastOrDefault();
                        if (defenders is { } shown)
                        {
                            theirsLast = shown;
                            if (FighterAssault.AbortsLanding(order, maxWave, shown))
                            {
                                retreated = true;
                                return "Y";
                            }
                        }
                        return "N";
                    },
                    MaxUses: 2),
                new(new Regex(@"\(Y/N\)|\[Y/N\]", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 4)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text) || IsCommandPromptText(prompt),
            cancellationToken).ConfigureAwait(false);

        bool landed = PlanetCommandPrompt.IsMatch(result.FinalPrompt.Text);
        if (landed)
        {
            await RunPlanetDialogAsync(
                "Leaving the assaulted planet", "Q", false,
                [new(new Regex(@"\(Y/N\)", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 2)],
                IsCommandPromptText, cancellationToken).ConfigureAwait(false);
        }
        return new PlanetAssaultResult(
            landed, retreated, sent, oursLeft, theirsLast,
            result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).TakeLast(30).ToArray());
    }

    internal static PlanetReport? ParsePlanetReport(IReadOnlyList<MtcServerPrompt> lines)
    {
        int headerIndex = -1;
        for (int index = lines.Count - 1; index >= 0; index--)
        {
            if (PlanetHeaderLine.IsMatch(lines[index].Text))
            {
                headerIndex = index;
                break;
            }
        }
        if (headerIndex < 0)
        {
            return null;
        }

        Match header = PlanetHeaderLine.Match(lines[headerIndex].Text);
        char classLetter = '?';
        string className = string.Empty;
        var rows = new List<PlanetProductionRow>();
        foreach (MtcServerPrompt line in lines.Skip(headerIndex + 1).Take(20))
        {
            Match classMatch = PlanetClassLine.Match(line.Text);
            if (classMatch.Success && classLetter == '?')
            {
                classLetter = classMatch.Groups["letter"].Value[0];
                className = classMatch.Groups["name"].Value;
                continue;
            }

            Match row = PlanetProductionLine.Match(line.Text);
            if (!row.Success)
            {
                continue;
            }

            PlanetProduct product = row.Groups["item"].Value switch
            {
                "Fuel Ore" => PlanetProduct.FuelOre,
                "Organics" => PlanetProduct.Organics,
                _ => PlanetProduct.Equipment
            };
            rows.Add(new PlanetProductionRow(
                product,
                ParseCount(row.Groups["colonists"].Value) ?? 0,
                (int?)ParseCount(row.Groups["per"].Value),
                ParseCount(row.Groups["amount"].Value) ?? 0,
                ParseCount(row.Groups["maximum"].Value) ?? 0,
                ParseCount(row.Groups["daily"].Value) ?? 0));
        }

        int? powerHops = null;
        foreach (MtcServerPrompt line in lines.Skip(headerIndex + 1).Take(30))
        {
            Match power = Regex.Match(line.Text, @"TransWarp power\s*=\s*([\d,]+)\s*hops", RegexOptions.IgnoreCase);
            if (power.Success && int.TryParse(power.Groups[1].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                    NumberStyles.None, CultureInfo.InvariantCulture, out int hops))
            {
                powerHops = hops;
                break;
            }
        }

        return new PlanetReport(
            int.Parse(header.Groups["number"].Value, CultureInfo.InvariantCulture),
            int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture),
            header.Groups["name"].Value,
            classLetter,
            className,
            rows)
        {
            PowerHops = powerHops,
            FreeHolds = PlanetReport.ReadFreeHolds(lines.Skip(headerIndex + 1).Take(30).Select(line => line.Text)),
            UnderConstruction = PlanetReport.ReadConstruction(lines.Skip(headerIndex + 1).Take(30).Select(line => line.Text))
        };

        static long? ParseCount(string text) =>
            long.TryParse(text.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.None,
                CultureInfo.InvariantCulture, out long value)
                ? value
                : null;
    }

    public async Task LeavePlanetAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        // Q from a planet submenu (for example "Planetary Attack Command") returns to the planet menu first.
        await RunPlanetDialogAsync(
                "Leaving the planet",
                "Q",
                false,
                [
                    // A second Q for a leftover "Planet command" line lands on the Command prompt and asks to quit the game
                    // (2026-12-12: 29 such Qs on three members, some followed by a dropped session).
                    new(PlanetCommandPrompt, (_, _) => "Q", MaxUses: 2, SettleFirst: true),
                    new(new Regex(@"Planetary Attack Command", RegexOptions.IgnoreCase), (_, _) => "Q"),
                    // A planet sub-command's opening question (observed 2026-11-29 12:16 around a reconnect: the lift-off
                    // stopped at "Display planet?" and the farm routine failed).
                    new(new Regex(@"Display planet", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 2),
                    // A treasury draw that lost its dialog to a fighter report leaves this question open (2026-12-12 03:03): Q backs out.
                    new(new Regex(@"Transfer To or From the Treasury", RegexOptions.IgnoreCase), (_, _) => "Q", MaxUses: 2, SettleFirst: true),
                    // Citadel work that ended early leaves the build offer open (2026-12-12 23:25, Farm 20809-1: 03 sat at it until
                    // the server dropped the connection). Declining costs nothing; the next visit asks again.
                    new(new Regex(@"construct one\?", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 1)
                ],
                IsCommandPromptText,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> BuildOrUpgradeCitadelAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        bool upgradeAsked = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Citadel construction or upgrade",
            "C",
            false,
            [
                // No citadel yet: the game states the cost and asks whether to build one.
                new(new Regex(@"(construct|build)[^\r\n]*\?|Do you wish to", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 3),
                new(new Regex(@"\(Y/N\)|\[Y/N\]", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 3),
                // Inside an existing citadel: request the next level once, then leave the citadel.
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (upgradeAsked)
                    {
                        return "Q";
                    }
                    upgradeAsked = true;
                    return "U";
                }, MaxUses: 4, SettleFirst: true),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 6)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Citadel] {string.Join(" / ", lines.TakeLast(40))}\n");
        return lines;
    }

    // The citadel Transporter (observed 2026-11-29): "This transporter has a range of 1 hops." then "Beam to what sector?
    // (U=Upgrade Q=Quit)"; U offers "The cost for a field upgrade to this transporter is 50,000. Each upgrade will increase
    // the range by one sector. Do you want to upgrade this transporter? (Y/N)".
    private static readonly Regex TransporterRangeLine = new(@"transporter has a range of (?<range>\d+) hop", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private const long TransporterUpgradeCost = 50_000;

    public async Task<IReadOnlyList<string>> BeamShipFromCitadelAsync(string agentId, int targetSector, int neededRange, long maxUpgradeSpend,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (targetSector <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetSector));
        }
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool transporterAsked = false;
        bool beamSent = false;
        bool upgradeRefused = false;
        int upgrades = 0;
        int? firstRange = null;
        bool gaveUp = false;
        int? Range() => (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= startedAt)
            .Select(line => TransporterRangeLine.Match(line.Text))
            .Where(match => match.Success)
            .Select(match => (int?)int.Parse(match.Groups["range"].Value, CultureInfo.InvariantCulture))
            .LastOrDefault();
        bool Short() => (getRecentServerLines?.Invoke() ?? [])
            .Any(line => line.Timestamp >= startedAt &&
                         Regex.IsMatch(line.Text, @"not have enough|can'?t afford|insufficient|cannot afford", RegexOptions.IgnoreCase));
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Citadel beam to {targetSector}",
            "C",
            false,
            [
                new(new Regex(@"Beam to what sector\?", RegexOptions.IgnoreCase), (_, _) =>
                {
                    firstRange ??= Range();
                    // The range line may not be printed again after an upgrade: count our own upgrades as well.
                    int range = Math.Max(Range() ?? 0, (firstRange ?? 0) + upgrades);
                    if (beamSent || gaveUp)
                    {
                        return PlanetDialogKeyOnly + "Q";
                    }
                    if (range < neededRange && !upgradeRefused && !Short() && (upgrades + 1) * TransporterUpgradeCost <= maxUpgradeSpend)
                    {
                        return PlanetDialogKeyOnly + "U";
                    }
                    if (range < neededRange)
                    {
                        gaveUp = true;
                        return PlanetDialogKeyOnly + "Q";
                    }
                    beamSent = true;
                    return targetSector.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: 60),
                // No corp fighter in the target sector to lock on (observed 2026-11-29 02:10): never beam blind.
                new(new Regex(@"make this transport blind", RegexOptions.IgnoreCase), (_, _) => PlanetDialogKeyOnly + "N", MaxUses: 2),
                // A locked beam (observed 2026-11-29 02:42): "All Systems Ready, shall we engage?" - yes for the beam we sent.
                new(new Regex(@"shall we engage", RegexOptions.IgnoreCase), (_, _) => PlanetDialogKeyOnly + (beamSent ? "Y" : "N"), MaxUses: 2),
                new(new Regex(@"upgrade this transporter\?", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (Short() || (upgrades + 1) * TransporterUpgradeCost > maxUpgradeSpend)
                    {
                        upgradeRefused = true;
                        return "N";
                    }
                    upgrades++;
                    return "Y";
                }, MaxUses: 60),
                // After an upgrade the game returns to the Citadel menu, not the beam prompt (observed 2026-11-29 01:34:
                // "50,000 credits have been deducted" then "Citadel command"): open the Transporter again until the range
                // is enough, the budget is spent, or the beam was sent.
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (transporterAsked && (beamSent || gaveUp || upgradeRefused || upgrades == 0))
                    {
                        return "Q";
                    }
                    transporterAsked = true;
                    return "B";
                }, MaxUses: 60, SettleFirst: true),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 6),
                // A beam confirmation is accepted; nothing else.
                new(new Regex(@"\(Y/N\)|\[Y/N\]", RegexOptions.IgnoreCase), (_, _) => beamSent ? "Y" : "N", MaxUses: 4)
            ],
            prompt => IsCommandPromptText(prompt) || PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[CitadelBeam] to {targetSector} (need {neededRange}, upgrades {upgrades}, range {Range()}): {string.Join(" / ", lines.TakeLast(16))}" + "\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> OrderCitadelTransporterAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        bool transporterAsked = false;
        bool upgradeSeen = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Citadel transporter",
            "C",
            false,
            [
                // Only the purchase offer is accepted (user transcript, 2026-11-28: "Would you like to place a subspace order
                // for one? (Y/N)").
                new(new Regex(@"place a subspace order for one\?\s*\(Y/N\)", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 1),
                // An installed Transporter asks "Beam to what sector? (U=..." (Mombot): look at its upgrade offer once (U),
                // then leave. Range upgrades are not bought here; the reply is journaled so they are learned first.
                new(new Regex(@"Beam to what sector\?", RegexOptions.IgnoreCase), (_, use) =>
                {
                    upgradeSeen = true;
                    return use == 0 ? "U" : "Q";
                }, AppendEnter: true, MaxUses: 2),
                new(new Regex(@"\(Y/N\)|\[Y/N\]", RegexOptions.IgnoreCase), (_, _) => upgradeSeen ? "N" : null, MaxUses: 3),
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (transporterAsked)
                    {
                        return "Q";
                    }
                    transporterAsked = true;
                    return "B";
                }, MaxUses: 3, SettleFirst: true),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4),
                // Any other question (an installed Transporter's own menu): leave without choosing.
                new(new Regex(@"\?\s*$|\(Y/N\)", RegexOptions.IgnoreCase), (_, _) => transporterAsked ? "Q" : null, MaxUses: 3)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Transporter] {string.Join(" / ", lines.TakeLast(30))}\n");
        return lines;
    }

    // Citadel "M" (Military Reaction Level): the percentage of planet fighters that attack a lander offensively. The exact
    // question was not recorded, so any percentage-style question is answered and anything else stops the dialog.
    private static readonly Regex MilitaryReactionQuestion = new(
        @"(offensive|reaction|percent|%|\(0\s*-\s*100\)).*\?|\?.*\[\d{1,3}\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<IReadOnlyList<string>> SetMilitaryReactionAsync(
        string agentId,
        int offensivePercent,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (offensivePercent is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(offensivePercent));
        }

        bool reactionAsked = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Citadel military reaction",
            "C",
            false,
            [
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (reactionAsked)
                    {
                        return "Q";
                    }
                    reactionAsked = true;
                    return "M";
                }, MaxUses: 3, SettleFirst: true),
                // A citadel without Combat Control offers to build it ("Do you wish to construct one?"): not without a
                // decision on the cost (observed 2026-11-27 on Farms 3 and 5); decline so the dialog ends cleanly.
                new(new Regex(@"construct one\?", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 1),
                new(MilitaryReactionQuestion, (_, _) => offensivePercent.ToString(CultureInfo.InvariantCulture), AppendEnter: true, MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Citadel] military reaction {offensivePercent}%: {string.Join(" / ", lines.TakeLast(20))}\n");
        return lines;
    }

    /// <summary>
    /// Shield Generator Control from Planet command: C (enter), G, then F (planet to ship, as the Rin reloader scripts send
    /// "g f&lt;N&gt; *") or T (ship to planet), the amount in planetary shields and Enter, then Q out of the generator and the
    /// citadel. The generator's own prompts are not read yet, so each unrecognised question is answered in turn: the key,
    /// the amount, then Q. The developer feedback capture of G shows the real text.
    /// </summary>
    public async Task<IReadOnlyList<string>> MovePlanetShieldsAsync(
        string agentId,
        bool toPlanet,
        int planetaryShields,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (planetaryShields is < 1 or > 1_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(planetaryShields));
        }
        bool generatorOpened = false;
        bool noCitadel = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            toPlanet ? "Store shields on the planet" : "Take shields from the planet",
            "C",
            false,
            [
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (generatorOpened)
                    {
                        return "Q";
                    }
                    generatorOpened = true;
                    return "G";
                }, MaxUses: 3, SettleFirst: true),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4),
                // A planet with no citadel offers to build one: decline, and report it below (corp-b 03 on Halcyon 03-1318-1,
                // 2026-12-21: the offer sat unanswered until the watchdog, then the member went silent for 30 minutes).
                new(new Regex(@"construct one\?", RegexOptions.IgnoreCase), (_, _) =>
                {
                    noCitadel = true;
                    return "N";
                }, MaxUses: 1),
                // The generator's two questions (captured 2026-12-07). Only these: a fighter report mid-dialog ate a keystroke.
                new(new Regex(@"Transfer To or From the Planetary Shield System", RegexOptions.IgnoreCase),
                    (_, _) => PlanetDialogKeyOnly + (toPlanet ? "T" : "F")),
                new(new Regex(@"How many shields", RegexOptions.IgnoreCase),
                    (_, _) => planetaryShields.ToString(CultureInfo.InvariantCulture), AppendEnter: true)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Citadel] shields {(toPlanet ? "to" : "from")} planet {planetaryShields}: {string.Join(" / ", lines.TakeLast(30))}\n");
        if (noCitadel)
        {
            throw new InvalidOperationException("This planet has no citadel, so it has no shield generator.");
        }
        // A citadel below the shield level says so at G (corp-a's level 3 citadel, 2026-12-22).
        if (lines.Any(line => line.Contains("does not have a Planetary Shielding System", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("This citadel has no shield generator yet (no Planetary Shielding System).");
        }
        return lines;
    }

    /// <summary>
    /// Read-only capture of one citadel menu item: C (enter), the key, Enter for every question's default, [Pause] answered,
    /// Q back out. Nothing is typed into an amount, so no setting changes.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReadCitadelMenuAsync(
        string agentId,
        char menuKey,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (!char.IsLetter(menuKey) || menuKey is 'Q' or 'q')
        {
            throw new ArgumentOutOfRangeException(nameof(menuKey));
        }
        bool opened = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Citadel menu {menuKey} capture",
            "C",
            false,
            [
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (opened)
                    {
                        return "Q";
                    }
                    opened = true;
                    return char.ToUpperInvariant(menuKey).ToString();
                }, MaxUses: 3, SettleFirst: true),
                // A bracketed default ("[0]", "[Y]") or any question: Enter keeps it, so nothing changes.
                new(new Regex(@"\[[^\]]*\]\s*\??\s*$|\?\s*$", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Citadel] menu {menuKey} capture: {string.Join(" / ", lines.TakeLast(30))}\n");
        return lines;
    }

    /// <summary>
    /// From Planet command: P (Change Population Levels) moves <paramref name="thousands"/> thousand colonists from one
    /// production group to another on this planet (TWX scripts send "pn1&lt;n&gt;*2": no display, from group, amount,
    /// to group). Answers only those prompts; returns the captured lines at Planet command.
    /// </summary>
    public async Task<IReadOnlyList<string>> ChangePopulationAsync(
        string agentId,
        PlanetProduct from,
        PlanetProduct to,
        int thousands,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (from == to || thousands <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(thousands));
        }
        int groupAsked = 0;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Changing population levels",
            "P",
            false,
            [
                new(new Regex(@"Display planet", RegexOptions.IgnoreCase), (_, _) => "N"),
                // Asked twice: the group they leave, then the group they join.
                new(new Regex(@"\(1\)\s*Ore,\s*\(2\)\s*Org\w*,?\s*(?:or)?\s*\(3\)\s*Equip", RegexOptions.IgnoreCase), (_, _) =>
                    ((int)(groupAsked++ == 0 ? from : to)).ToString(CultureInfo.InvariantCulture), MaxUses: 2),
                new(new Regex(@"How many .*(?:colonists|groups|people)", RegexOptions.IgnoreCase),
                    (_, _) => thousands.ToString(CultureInfo.InvariantCulture), AppendEnter: true)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Planet] population {from}->{to} {thousands}k: {string.Join(" / ", lines.TakeLast(20))}\n");
        return lines;
    }

    // Planet "T": "Display planet?" N, "(L)eave or (T)ake", "(1)Ore, (2)Org or (3)Equipment", then
    // "How many holds of <product> do you want to take/leave ([offered] ...)?" (TWX scripts send "tnl1*" / "tnt1<n>*").
    private static readonly Regex PlanetProductAmountPrompt = new(
        @"How many holds of .+? do you want to (?:take|leave)[^\[]*\[(?<offered>[\d,]+)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<int> MovePlanetProductAsync(
        string agentId,
        PlanetProduct product,
        bool take,
        int units,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        int moved = 0;
        // A fighter report redisplays "Planet command" before the game takes our T. Ending on that left "(L)eave or (T)ake"
        // open; the Q that followed is ignored there without a reply, and the silence dropped the connection (2026-12-12).
        bool directionChosen = false;
        bool productChosen = false;
        int earlyPlanetPrompts = 0;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            take ? "Taking planet product" : "Leaving planet product",
            "T",
            false,
            [
                new(new Regex(@"Display planet", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"\(L\)eave or \(T\)ake", RegexOptions.IgnoreCase), (_, _) =>
                {
                    directionChosen = true;
                    return take ? "T" : "L";
                }),
                new(PlanetCommandPrompt, (_, _) => PlanetDialogSkip, MaxUses: 1),
                // The menu line or the question alone (corp-a's CEO, 2026-12-23 02:06, stopped at "Which product are you taking?"):
                // answered once, whichever comes first.
                new(new Regex(@"\(1\)\s*Ore|Which product are you (?:taking|leaving)", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        if (productChosen)
                        {
                            return PlanetDialogSkip;
                        }
                        productChosen = true;
                        return ((int)product).ToString(CultureInfo.InvariantCulture);
                    }, MaxUses: 3),
                new(PlanetProductAmountPrompt,
                    (match, _) =>
                    {
                        int offered = ParseCombatNumber(match.Groups["offered"].Value) ?? 0;
                        moved = Math.Max(0, Math.Min(units, offered));
                        return moved.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text) && (directionChosen || earlyPlanetPrompts++ > 0),
            cancellationToken).ConfigureAwait(false);
        moved = KeyTiming.AcceptedAmount(result.Lines.Select(line => line.Text), moved);
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PlanetProduct] {(take ? "take" : "leave")} {product} x{moved}: " +
            $"{string.Join(" / ", result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).TakeLast(12))}\n");
        return moved;
    }

    // Planet "M" (Change Military Levels): "Display planet?" N, "(L)eave or (T)ake Fighters?" T, then the amount
    // ("How many fighters do you want to take ([offered] ...)?"); TWX scripts send "mnt*" to take the maximum.
    private static readonly Regex PlanetFighterAmountPrompt = new(
        @"How many (?:fighters|of them)[^\[]*?\btake\b[^\[]*\[(?<offered>[\d,]+)\]|How many fighters[^\[]*\[(?<offered>[\d,]+)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<int> TakePlanetFightersAsync(
        string agentId,
        int keepOnPlanet,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        int taken = 0;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Taking planet fighters",
            "M",
            false,
            [
                new(new Regex(@"Display planet", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"\(L\)eave or \(T\)ake", RegexOptions.IgnoreCase), (_, _) => "T"),
                new(PlanetFighterAmountPrompt,
                    (match, _) =>
                    {
                        int offered = ParseCombatNumber(match.Groups["offered"].Value) ?? 0;
                        taken = Math.Max(0, offered - Math.Max(0, keepOnPlanet));
                        return taken.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PlanetFighters] take x{taken}: " +
            $"{string.Join(" / ", result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).TakeLast(12))}\n");
        return taken;
    }

    private static readonly Regex PlanetFightersOnPlanetLine = new(
        @"There are currently (?<n>[\d,]+) Fighters on this planet", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<int> LeavePlanetFightersAsync(
        string agentId,
        int targetOnPlanet,
        int maximumFromShip,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        int onPlanet = -1;
        int left = 0;
        bool leaving = true;
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Leaving planet fighters",
            "M",
            false,
            [
                // The count can arrive as its own prompt: note it and send nothing.
                new(PlanetFightersOnPlanetLine, (match, _) =>
                {
                    onPlanet = ParseCombatNumber(match.Groups["n"].Value) ?? -1;
                    return PlanetDialogSkip;
                }, MaxUses: 2),
                new(new Regex(@"Display planet", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"\(L\)eave or \(T\)ake", RegexOptions.IgnoreCase), (_, _) =>
                {
                    // "There are currently N Fighters on this planet." precedes this question; a dialog step on it
                    // stalled the menu (observed 2026-11-25), so read it from the recent lines instead.
                    Match? count = (getRecentServerLines?.Invoke() ?? [])
                        .Where(line => line.Timestamp >= startedAt)
                        .Select(line => PlanetFightersOnPlanetLine.Match(line.Text))
                        .LastOrDefault(match => match.Success);
                    if (count is not null)
                    {
                        onPlanet = ParseCombatNumber(count.Groups["n"].Value) ?? onPlanet;
                    }
                    // Already defended (or the count is unknown): leave the menu without moving anything.
                    leaving = onPlanet >= 0 && onPlanet < targetOnPlanet && maximumFromShip > 0;
                    return leaving ? "L" : "Q";
                }),
                new(new Regex(@"How many fighters[^\[]*\[(?<offered>[\d,]+)\]", RegexOptions.IgnoreCase),
                    (match, _) =>
                    {
                        int offered = ParseCombatNumber(match.Groups["offered"].Value) ?? 0;
                        left = leaving
                            ? Math.Max(0, Math.Min(Math.Min(offered, maximumFromShip), targetOnPlanet - Math.Max(0, onPlanet)))
                            : 0;
                        return left.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PlanetFighters] leave x{left} (planet had {onPlanet}): " +
            $"{string.Join(" / ", result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).TakeLast(12))}\n");
        // -1: the planet is not known to hold the target defence (unknown count, or too few fighters to spare).
        return onPlanet >= 0 && onPlanet + left >= targetOnPlanet ? left : -1;
    }

    // Citadel "T" (Treasury Fund Transfers): T = to the treasury, F = from it, then the amount (mombot sends
    // "T T <credits>*"). Starts and ends at Planet command.
    public Task<IReadOnlyList<string>> DepositCitadelTreasuryAsync(
        string agentId,
        long amount,
        CancellationToken cancellationToken = default) =>
        TransferCitadelTreasuryAsync(agentId, amount, toTreasury: true, cancellationToken);

    public Task<IReadOnlyList<string>> WithdrawCitadelTreasuryAsync(
        string agentId,
        long amount,
        CancellationToken cancellationToken = default) =>
        TransferCitadelTreasuryAsync(agentId, amount, toTreasury: false, cancellationToken);

    public Task<IReadOnlyList<string>> WithdrawCitadelTreasuryAsync(
        string agentId,
        long amount,
        long keepInTreasury,
        CancellationToken cancellationToken = default) =>
        TransferCitadelTreasuryAsync(agentId, amount, toTreasury: false, cancellationToken, keepInTreasury);

    // "Transfer To or From the Treasury (T/F) [F]?" then "How much to transfer?" (observed 2026-11-25).
    private async Task<IReadOnlyList<string>> TransferCitadelTreasuryAsync(
        string agentId,
        long amount,
        bool toTreasury,
        CancellationToken cancellationToken,
        long? keepInTreasury = null)
    {
        ValidateAgentId(agentId);
        bool treasuryAsked = false;
        bool amountSent = false;
        bool noCitadel = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            toTreasury ? "Citadel treasury deposit" : "Citadel treasury withdrawal",
            "C",
            false,
            [
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (treasuryAsked)
                    {
                        return "Q";
                    }
                    treasuryAsked = true;
                    return "T";
                }, MaxUses: 4, SettleFirst: true),
                // A planet without a citadel offers to build one (corp-b 03, 2026-12-20: the unanswered question held the connection for 280 s
                // until the server dropped it, with 137,000,000 aboard): decline and report it.
                new(new Regex(@"construct one\?|(?:construct|build)[^\r\n]*citadel[^\r\n]*\?", RegexOptions.IgnoreCase), (_, _) =>
                {
                    noCitadel = true;
                    return "N";
                }, MaxUses: 1),
                new(new Regex(@"\(T\)[^\r\n]*\(F\)|\bto or from\b|\(F\)rom|\(T/F\)", RegexOptions.IgnoreCase), (_, _) => toTreasury ? "T" : "F"),
                new(new Regex(@"How many credits|credits do you want|How much", RegexOptions.IgnoreCase), (_, _) =>
                {
                    amountSent = true;
                    if (!toTreasury && keepInTreasury is { } keep)
                    {
                        // Capped against the live balance the citadel just printed, not the caller's remembered one.
                        long? live = LLMSurvivingProxyAgent.Core.CitadelTreasury.LastBalance(
                            (getRecentServerLines?.Invoke() ?? []).TakeLast(30).Select(line => line.Text));
                        amount = LLMSurvivingProxyAgent.Core.CitadelTreasury.CappedWithdrawal(amount, live, keep);
                    }
                    return amount.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Treasury] {(toTreasury ? "deposit" : "withdraw")} {amount} sent={amountSent}: {string.Join(" / ", lines.TakeLast(20))}\n");
        if (noCitadel)
        {
            throw new InvalidDataException("This planet has no citadel.");
        }
        if (!amountSent)
        {
            throw new InvalidOperationException("The citadel never asked for a treasury amount: " + string.Join(" | ", lines.TakeLast(8)));
        }
        return lines;
    }

    private static readonly Regex UndergroundPassword = new(LLMSurvivingProxyAgent.Runtime.CorpPlaystyle.PasswordTold, RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// The keys are tt-buster's: at StarDock "tt" and "mafia" ask the Grimy Trader, "will ye pay?" names his price, "u" and the password open the
    /// Underground, "p", a name and "y" post a contract. A question that nobody recorded stops the dialog, with its text in the debug log.
    /// </summary>
    public async Task<ContractPosting> PostContractAsync(string agentId, string trader, long credits, long passwordCredits, string? password, string? newPassword,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(trader);
        EnsureAtCommandPromptFor("Posting a contract");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool talked = password is not null, changed = false, asked = false, refused = false, knocked = false, inside = false, posted = false, named = false, replied = false, paid = false;
        string? Password() => password ?? (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= startedAt)
            .Select(line => UndergroundPassword.Match(line.Text)).LastOrDefault(match => match.Success)?.Groups["word"].Value;
        PlanetDialogResult result;
        try
        {
        result = await RunPlanetDialogAsync(
            "Posting a contract",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S"),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!talked)
                    {
                        talked = true;
                        return "T";
                    }
                    // One try only: whoever keeps getting the password wrong is murdered there.
                    if (!knocked && Password() is not null)
                    {
                        knocked = true;
                        return "U";
                    }
                    return "Q";
                }, MaxUses: 4, SettleFirst: true),
                new(new Regex(@"<Tavern>", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "T" : "Q", MaxUses: 3, SettleFirst: true),
                new(new Regex(@"(?<price>[\d,]{3,}).*will ye pay|will ye pay", RegexOptions.IgnoreCase), (match, _) =>
                {
                    bool fair = long.TryParse(match.Groups["price"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out long price) &&
                                price <= passwordCredits;
                    refused = !fair;
                    return fair ? "Y" : "N";
                }),
                new(new Regex(@"Your reply\s*:", RegexOptions.IgnoreCase), (_, _) =>
                {
                    replied = true;
                    return Password();
                }, AppendEnter: true),
                // The Grimy Trader's offer names a password too: the rule below said no to it (corp-f's and corp-e's 02, 2026-12-28 12:26).
                new(new Regex(LLMSurvivingProxyAgent.Runtime.CorpPlaystyle.PasswordOffer, RegexOptions.IgnoreCase), (_, _) => refused ? "N" : "Y", MaxUses: 2),
                // "(Y/N)" first, then the new word itself.
                new(new Regex(@"change.*password|new password|password.*\?", RegexOptions.IgnoreCase), (match, use) =>
                {
                    inside = true;
                    if (newPassword is null)
                    {
                        return PlanetDialogKeyOnly + "N";
                    }
                    if (use == 0)
                    {
                        return PlanetDialogKeyOnly + "Y";
                    }
                    changed = true;
                    return newPassword;
                }, AppendEnter: true, MaxUses: 3),
                new(new Regex(@"<Underground>", RegexOptions.IgnoreCase), (_, _) =>
                {
                    inside = true;
                    if (posted)
                    {
                        return "Q";
                    }
                    posted = true;
                    return "P";
                }, MaxUses: 3, SettleFirst: true),
                new(new Regex(@"Do you mean", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 2),
                new(new Regex(@"\(Y/N\)|\[Y/N\]", RegexOptions.IgnoreCase), (_, _) => replied ? "Y" : null, MaxUses: 3),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 40),
                // In the Underground after P: whom, then how much.
                new(new Regex(@"\S"), (_, _) =>
                {
                    // Past the door the wording was never seen, so the keys follow tt-buster's order: Y, the new word, P, whom, how much, Q.
                    switch (LLMSurvivingProxyAgent.Runtime.CorpPlaystyle.NextUndergroundAnswer(replied, inside && newPassword is not null && !changed, posted, named, paid))
                    {
                        case LLMSurvivingProxyAgent.Runtime.UndergroundAnswer.NewWord:
                            changed = true;
                            return newPassword;
                        case LLMSurvivingProxyAgent.Runtime.UndergroundAnswer.Post:
                            inside = posted = true;
                            return PlanetDialogKeyOnly + "P";
                        case LLMSurvivingProxyAgent.Runtime.UndergroundAnswer.Trader:
                            named = true;
                            return trader;
                        case LLMSurvivingProxyAgent.Runtime.UndergroundAnswer.Credits:
                            paid = true;
                            return credits.ToString(CultureInfo.InvariantCulture);
                        case LLMSurvivingProxyAgent.Runtime.UndergroundAnswer.Leave:
                            return PlanetDialogKeyOnly + "Q";
                        default:
                            return null;
                    }
                }, AppendEnter: true, MaxUses: 8),
                // At the Grimy Trader's table: the topic, then "yes" to his offer, then an empty line to leave.
                new(new Regex(@"\S"), (_, _) =>
                {
                    if (!talked || knocked)
                    {
                        return null;
                    }
                    if (!asked)
                    {
                        asked = true;
                        return "mafia";
                    }
                    return Password() is null && !refused ? PlanetDialogKeyOnly + "Y" : string.Empty;
                }, AppendEnter: true, MaxUses: 4)
            ],
            IsCommandPromptText,
            cancellationToken,
            settledLinesAsk: true).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or TimeoutException)
        {
            // Say what it stopped at, with the passwords hidden: "did not finish within 90 seconds" taught nothing (2026-12-28 10:25).
            string stopped = string.Join(" / ", (getRecentServerLines?.Invoke() ?? []).Concat(GetRecentPromptObservations().Where(prompt => !prompt.IsPresenceHeartbeat))
                .Where(line => line.Timestamp >= startedAt).OrderBy(line => line.Timestamp)
                .Select(line => Hide(UndergroundPassword.Replace(line.Text.Trim(), "password today is (hidden)"))).Where(text => text.Length > 0).Distinct().TakeLast(8));
            throw new InvalidDataException($"The visit to the Underground stopped at: {stopped}", exception);
        }
        string[] lines = result.Lines.Select(line => Hide(UndergroundPassword.Replace(line.Text.TrimEnd(), "password today is (hidden)"))).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Contract] {credits} on {trader}: {string.Join(" / ", lines.TakeLast(40))}\n");
        return new ContractPosting(lines, inside, changed, !inside ? null : changed ? newPassword : Password());

        // The journal and the corp's prompts never show a password in force.
        string Hide(string text)
        {
            foreach (string? word in new[] { password, newPassword })
            {
                text = word is { Length: > 0 } ? text.Replace(word, "(hidden)", StringComparison.OrdinalIgnoreCase) : text;
            }
            return text;
        }
    }

    public async Task<IReadOnlyList<string>> AttackColonistsAsync(string agentId, int fighters, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        // "<Destroy Planet>": <D> Use Atomic Detonators, <A> Attack Colonists, <Q> Never Mind. After A comes "Do you wish to kill off some Colonists?"
        // (2026-12-28); what follows a yes was not seen yet, so the likely questions are answered and any other stops the dialog with its text in the log.
        bool attacked = false;
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        PlanetDialogResult result;
        try
        {
        result = await RunPlanetDialogAsync(
            "Attacking the colonists",
            "Z",
            false,
            [
                new(new Regex(@"Planetary Attack Command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    string answer = attacked ? "Q" : "A";
                    attacked = true;
                    return answer;
                }, MaxUses: 3),
                new(new Regex(@"How many fighters do you wish to use.*", RegexOptions.IgnoreCase),
                    (match, use) => (use == 0 ? LLMSurvivingProxyAgent.Runtime.CorpPlaystyle.FightersToUse(match.Value, fighters) : 0)
                        .ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true, MaxUses: 3),
                new(new Regex(@"\(1\)\s*Ore|\(1\).*\(2\).*\(3\)", RegexOptions.IgnoreCase), (_, _) => "1", MaxUses: 3),
                new(new Regex(LLMSurvivingProxyAgent.Runtime.CorpPlaystyle.KillColonistsQuestion, RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 3),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 4)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or TimeoutException)
        {
            // Leave the open question, or the Q that lifts off lands in it; and say what it was.
            await submitCommand("N", true).WaitAsync(cancellationToken).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            string asked = string.Join(" / ", (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= startedAt)
                .Select(line => line.Text.Trim()).Where(text => text.Length > 0).TakeLast(8));
            throw new InvalidDataException($"The attack on the colonists stopped at a question it does not know: {asked}", exception);
        }
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Planet] Attack colonists with up to {fighters}: {string.Join(" / ", lines.TakeLast(20))}\n");
        return lines;
    }

    private static readonly Regex DestroyedPlanetLine = new(
        @"blowing up this planet|out of\s+the blast range|watch the destruction", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task DestroyLandedPlanetAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        PlanetDialogResult result;
        try
        {
            result = await RunPlanetDialogAsync(
            "Destroying the planet",
            "Z",
            false,
            [
                // Z opens "<Destroy Planet>": <D> Use Atomic Detonators at "Planetary Attack Command [Q]", then confirm.
                new(new Regex(@"Planetary Attack Command", RegexOptions.IgnoreCase), (_, _) => "D"),
                new(new Regex(@"\(Y/N\)|\[Y/N\]|sure", RegexOptions.IgnoreCase), (_, _) => "Y"),
                new(new Regex(@"Detonat|\(D\)", RegexOptions.IgnoreCase), (_, _) => "D")
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException) when ((getRecentServerLines?.Invoke() ?? [])
                                               .Where(line => line.Timestamp >= startedAt)
                                               .Any(line => DestroyedPlanetLine.IsMatch(line.Text)))
        {
            // The blast happened; what stopped the dialog came after it: a toll fighter's "Option? (A,D,I,R,P,S,?)" as the ship
            // returned to the sector (corp-a's CEO at farm site 5314, 2026-12-23 06:05). The fighter-encounter handler answers it.
            TWXProxy.Core.GlobalModules.DebugLog("[Planet] Destroying the planet: the blast was confirmed before the dialog stopped.\n");
            return;
        }
        if (!result.Lines.Any(line => DestroyedPlanetLine.IsMatch(line.Text)))
        {
            throw new InvalidOperationException("The planet destruction was not confirmed by the server.");
        }
    }

    public Task<int> TakeColonistsAtTerraAsync(string agentId, CancellationToken cancellationToken = default) =>
        TakeColonistsAtTerraAsync(agentId, int.MaxValue, cancellationToken);

    public async Task<int> TakeColonistsAtTerraAsync(string agentId, int maximumGroups, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        await KeyTiming.WithinAsync(isAtCommandPrompt, KeyTiming.PromptGrace, cancellationToken).ConfigureAwait(false);
        EnsureAtCommandPromptFor("Taking colonists at Terra");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        int taken = 0;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Taking colonists at Terra",
            "L",
            false,
            [
                new(new Regex(@"Land on which planet", RegexOptions.IgnoreCase),
                    (_, _) => (FindPlanetNumber(
                            (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= startedAt),
                            "Terra") ?? 1).ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true),
                // Asked again when nothing was taken (observed 2026-11-28 19:28: the repeat went unanswered): leave then.
                new(new Regex(@"\(L\)eave or \(T\)ake Colonists", RegexOptions.IgnoreCase), (_, use) => use == 0 ? "T" : "Q", MaxUses: 3),
                new(new Regex(@"How many groups of Colonists do you want to take \(\[(?<holds>\d+)\]", RegexOptions.IgnoreCase),
                    (match, _) =>
                    {
                        taken = Math.Min(int.Parse(match.Groups["holds"].Value, CultureInfo.InvariantCulture), Math.Max(1, maximumGroups));
                        return taken >= int.Parse(match.Groups["holds"].Value, CultureInfo.InvariantCulture)
                            ? string.Empty
                            : taken.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        if (taken == 0)
        {
            throw new InvalidOperationException("Terra had no room for colonists ([0] empty holds).");
        }

        if (!await WaitForServerLineAsync(result, startedAt, "Colonists file aboard", cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Terra did not confirm the colonists boarding.");
        }

        return taken;
    }

    // The dialog's captured lines can miss a line that is still being decoded; look again in the live feed for ~2s.
    private async Task<bool> WaitForServerLineAsync(
        PlanetDialogResult result,
        DateTimeOffset since,
        string text,
        CancellationToken cancellationToken)
    {
        if (result.Lines.Any(line => line.Text.Contains(text, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        for (int attempt = 0; attempt < 10; attempt++)
        {
            if ((getRecentServerLines?.Invoke() ?? [])
                .Any(line => line.Timestamp >= since && line.Text.Contains(text, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    public async Task<IReadOnlyList<string>> TakeColonistsFromPlanetAsync(
        string agentId,
        PlanetProduct product,
        int groups,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (groups <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(groups));
        }
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Taking colonists from the planet",
            "S",
            false,
            [
                new(new Regex(@"Display planet", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"\(L\)eave or \(T\)ake Colonists", RegexOptions.IgnoreCase), (_, _) => "T"),
                new(new Regex(@"\(1\)Ore, \(2\)Org or \(3\)Equipment", RegexOptions.IgnoreCase),
                    (_, _) => ((int)product).ToString(CultureInfo.InvariantCulture)),
                new(new Regex(@"How many groups of Colonists do you want to take", RegexOptions.IgnoreCase),
                    (_, _) => groups.ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Planet] took {groups} colonist groups from {product}: {string.Join(" / ", lines.TakeLast(12))}\n");
        return lines;
    }

    public async Task LeaveColonistsAsync(
        string agentId,
        PlanetProduct product,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Leaving colonists",
            "S",
            false,
            [
                new(new Regex(@"Display planet", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"\(L\)eave or \(T\)ake Colonists", RegexOptions.IgnoreCase), (_, _) => "L"),
                new(new Regex(@"\(1\)Ore, \(2\)Org or \(3\)Equipment", RegexOptions.IgnoreCase),
                    (_, _) => ((int)product).ToString(CultureInfo.InvariantCulture)),
                new(new Regex(@"How many groups of Colonists do you want to leave", RegexOptions.IgnoreCase),
                    (_, _) => string.Empty,
                    AppendEnter: true)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        if (!await WaitForServerLineAsync(result, startedAt, "Colonists disembark", cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The planet did not confirm the colonists disembarking.");
        }
    }


}
