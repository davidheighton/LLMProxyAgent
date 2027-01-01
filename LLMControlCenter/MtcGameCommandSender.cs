using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace MTC;

internal sealed record MtcServerPrompt(
    DateTimeOffset Timestamp,
    string Text,
    bool IsPresenceHeartbeat = false,
    DateTimeOffset? PromptObservedAt = null,
    bool IsCurrentPromptConfirmed = false);

internal sealed partial class MtcGameCommandSender(
    string agentId,
    Func<string, bool, Task<MtcRpcActionResult>> submitCommand,
    Func<string, Task<MtcRpcActionResult>> runWorldTradeScript,
    Func<string, Task<MtcRpcActionResult>> runCimScript,
    Func<Task<bool>> isWorldTradeModeRunning,
    Func<bool> isAtCommandPrompt,
    Func<DateTime> getLastPortCim,
    Func<DateTimeOffset, CancellationToken, Task> waitForCimCompletion,
    Func<IReadOnlyList<MtcServerPrompt>> getRecentServerPrompts,
    Func<bool> isNativeHaggleEnabled,
    bool commandsApproved,
    Func<string, Task<MtcRpcActionResult>>? runDockShopperScript = null,
    Func<Task<bool>>? isDockShopperRunning = null,
    Func<Task<bool>>? isMassColoniseRunning = null,
    Func<string, Task<MtcRpcActionResult>>? stopScriptByName = null,
    Func<IReadOnlyList<MtcServerPrompt>>? getRecentServerLines = null,
    Func<GameScriptInputPrompt?>? getCurrentScriptInputPrompt = null,
    Action<bool>? setNativeHaggleEnabled = null,
    Func<GameScriptInputPrompt, string, Task<MtcRpcActionResult>>? submitScriptInput = null,
    Func<Task<bool>>? isMassUpgradeRunning = null,
    Func<string, Task<bool>>? isScriptRunning = null,
    Func<Task<IReadOnlyList<string>>>? getRunningScripts = null) :
    IGameCommandSender,
    IAutonomousGameLoginInputSender,
    IAutonomousGameScriptRunner,
    IAutonomousGameCimRefresher,
    IAutonomousPortTradePromptRecovery,
    IAutonomousPlanetOperations,
    IAutonomousCombatOperations
{
    private const string WorldTradeScriptReference = WorldTradeScriptStartPolicy.ScriptReference;
    private const string DockShopperScriptReference = "ship-upgrades/ls-dock-shopper-v33.ts";
    private static readonly TimeSpan MaximumPromptAge = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PortTradeCommandQuietPeriod = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StarDockPromptTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RefurbQuoteTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RefurbQuoteRowSpread = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QuickStatsTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MovementPromptObservationWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MovementPromptCompletionTimeout = TimeSpan.FromSeconds(15);
    private static readonly Regex PortTradeQuantityPrompt = new(
        @"How many holds of\s+(?<product>Fuel Ore|Organics|Equipment)\s+do you want to\s+(?<action>buy|sell)\s+\[(?<quantity>[\d,]+)\]\s*\?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PortChoicePrompt = new(
        @"Enter your choice\s*\[T\]\s*\?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PortTradeOfferPrompt = new(
        @"Your offer\s*\[\s*(?<price>[\d,]+)\s*\]\s*\?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MoveSectorPrompt = new(
        @"Which\s+Sector\s*(?:\[\s*\d+\s*\]\s*)?\?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CommandSectorPrompt = new(
        @"Command\s*\[\s*TL\s*=[^\]]*\]\s*:\s*\[\s*(?<sector>\d+)\s*\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SectorDisplayLine = new(
        @"^\s*Sector\s*:\s*(?<sector>\d+)\s+in\s+(?<constellation>.+?)\s*\.?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BeaconDisplayLine = new(
        @"^\s*Beacon\s*:\s*(?<beacon>.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FighterDeploymentQuantityPrompt = new(
        @"How many fighters do you want defending this sector\?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ShipFighterCountLine = new(
        @"^\s*Fighters\s*:\s*(?<count>[\d,]+)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private int _commandsApproved = commandsApproved ? 1 : 0;
    private int _loginInputApproved;
    private Func<string?>? _scriptPasswordProvider;
    private Action<Func<string?>?>? _setScriptPasswordProvider;

    public void SetCommandsApproved(bool approved) =>
        Volatile.Write(ref _commandsApproved, approved ? 1 : 0);

    public void ConfigureScriptPasswordProvider(
        Func<string?> passwordProvider,
        Action<Func<string?>?> setPasswordProvider)
    {
        ArgumentNullException.ThrowIfNull(passwordProvider);
        ArgumentNullException.ThrowIfNull(setPasswordProvider);
        _scriptPasswordProvider = passwordProvider;
        _setScriptPasswordProvider = setPasswordProvider;
    }

    public void SetLoginInputApproved(bool approved)
    {
        Volatile.Write(ref _loginInputApproved, approved ? 1 : 0);
        _setScriptPasswordProvider?.Invoke(approved ? _scriptPasswordProvider : null);
    }

    public async Task RecoverUntrackedPortTradeAsync(
        string currentAgentId,
        DateTimeOffset promptObservedAt,
        TradeProduct? followUpBuyProduct = null,
        CancellationToken cancellationToken = default,
        long? availableCredits = null,
        TradeProduct? requestedProduct = null,
        bool sellingExistingCargo = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PortTrade] Untracked recovery requestedProduct={requestedProduct?.ToString() ?? "none"} sellingExistingCargo={sellingExistingCargo} followUpBuyProduct={followUpBuyProduct?.ToString() ?? "none"} availableCredits={availableCredits?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.\n");

        if (!string.Equals(currentAgentId, agentId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Agent '{currentAgentId}' is not attached to the active MTC session.");
        }
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "Untracked port-trade recovery is disabled until MTC action approval is enabled.");
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        MtcServerPrompt[] recentPrompts = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now && !prompt.IsPresenceHeartbeat)
            .OrderByDescending(prompt => prompt.Timestamp)
            .ToArray();
        MtcServerPrompt? currentPrompt = recentPrompts.FirstOrDefault();
        bool isQuantityPrompt = currentPrompt is not null &&
            TryParsePortTradeQuantityPrompt(currentPrompt.Text, out _, out _, out _);
        bool isOfferPrompt = currentPrompt?.Text.StartsWith(
            "Your offer",
            StringComparison.OrdinalIgnoreCase) == true;
        if (currentPrompt is not null && currentPrompt.Timestamp > promptObservedAt && !isQuantityPrompt && !isOfferPrompt)
        {
            throw new PortTradeAnsweredException("The port-trade prompt was already answered; the game is at a later prompt.");
        }

        PortTradeQuoteSelection? recoveredQuoteSelection = null;
        if (isOfferPrompt && currentPrompt is not null)
        {
            MtcServerPrompt? precedingPrompt = recentPrompts
                .Where(prompt => prompt.Timestamp < currentPrompt.Timestamp)
                .FirstOrDefault();
            if (precedingPrompt is not null &&
                Math.Abs((precedingPrompt.Timestamp - promptObservedAt).TotalSeconds) <=
                    MaximumPromptAge.TotalSeconds &&
                TryParsePortTradeQuantityPrompt(
                    precedingPrompt.Text,
                    out TradeProduct offeredProduct,
                    out bool offeredAsSale,
                    out _))
            {
                recoveredQuoteSelection = new PortTradeQuoteSelection(
                    offeredProduct,
                    offeredAsSale,
                    Quantity: null);
            }
        }

        if (promptObservedAt > now ||
            now - promptObservedAt > MaximumPromptAge ||
            currentPrompt is null ||
            now - currentPrompt.Timestamp > MaximumPromptAge ||
        (isAtCommandPrompt() && !isOfferPrompt) ||
            (!isQuantityPrompt && !isOfferPrompt) ||
            (isOfferPrompt && recoveredQuoteSelection is null))
        {
            throw new InvalidOperationException(
            "MTC could not correlate a fresh active port-trade prompt to its selected product; no response was sent.");
        }

        await WithNativeHaggleSuppressedAsync(() =>
            CompletePortTradeAsync(
                currentPrompt.Timestamp,
                requestedProduct,
                sellingExistingCargo,
                followUpBuyProduct,
                availableCredits,
                cancellationToken,
                recoveredQuoteSelection)).ConfigureAwait(false);
    }

    public async Task SendLoginInputAsync(
        string currentAgentId,
        ReadOnlyMemory<byte> input,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.Equals(currentAgentId, agentId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Agent '{currentAgentId}' is not attached to the active MTC session.");
        }
        if (Volatile.Read(ref _loginInputApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "Autonomous login input is disabled until the Meridian session is started.");
        }
        if (input.Length is < 1 or > 129)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Login input must be one short line.");
        }

        byte[] bytes = input.ToArray();
        for (int index = 0; index < bytes.Length; index++)
        {
            byte value = bytes[index];
            bool isTrailingEnter = value == (byte)'\r' && index == bytes.Length - 1;
            if (!isTrailingEnter && value is < 0x20 or > 0x7E)
            {
                throw new ArgumentException(
                    "Autonomous login input must contain printable ASCII and at most one trailing Enter.",
                    nameof(input));
            }
        }

        string line = Encoding.ASCII.GetString(bytes);
        MtcRpcActionResult result = await submitCommand(line, false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected autonomous login input: {result.Message}");
        }
    }

    public Task SendAsync(
        string currentAgentId,
        GameCommand command,
        CancellationToken cancellationToken = default) =>
        SendAsync(
            currentAgentId,
            new GameCommandRequest(command),
            cancellationToken);

    public async Task SendAsync(
        string currentAgentId,
        GameCommandRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentAgentId);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.Equals(currentAgentId, agentId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Agent '{currentAgentId}' is not attached to the active MTC session.");
        }
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "LLM-issued game commands are disabled until MTC action approval is enabled.");
        }
        if (!Enum.IsDefined(request.Command))
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }

        if (request.Command == GameCommand.DeclineAutopilotEngagement)
        {
            EnsureCurrentAutopilotConfirmationPrompt();
        }

        if (request.Command == GameCommand.ExitNavPointSelection)
        {
            if (request.TargetSector is not null || request.Product is not null)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            await ExitNavPointSelectionAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Command == GameCommand.MoveToSector)
        {
            if (request.TargetSector is null ||
                request.TargetSector.Value is <= 0 or > 65535 ||
                request.Product is not null)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            await MoveToSectorAsync(request.TargetSector.Value, cancellationToken, request.ObserveMovement, request.EnterAvoided)
                .ConfigureAwait(false);
            return;
        }

        if (request.Command == GameCommand.ResolveFighterEncounter)
        {
            if (request.TargetSector is not null || request.Product is not null)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            await ResolveFighterEncounterAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Command == GameCommand.FleeCombat)
        {
            if (request.TargetSector is not null || request.Product is not null)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            await AnswerLatestPromptAsync("CombatAction", "F", "flee combat", cancellationToken, appendEnter: false)
                .ConfigureAwait(false);
            return;
        }

        if (request.Command == GameCommand.LeaveFighterDeploymentUnchanged)
        {
            if (request.TargetSector is not null || request.Product is not null)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            await LeaveFightersAsTheyAreAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Command == GameCommand.BackOutOfStalledMenu)
        {
            if (request.TargetSector is not null || request.Product is not null)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            // A submenu nobody is answering: send Q only when the prompt itself offers a quit key.
            // Fighter and toll reports scroll past a menu prompt and, as the newest line, hid it from this check (2026-12-21).
            MtcServerPrompt? stalled = GetRecentPromptObservations()
                .Where(prompt => !prompt.IsPresenceHeartbeat &&
                                 !Regex.IsMatch(prompt.Text, @"Deployed Fighters Report|paid the toll|entered sector", RegexOptions.IgnoreCase))
                .OrderByDescending(prompt => prompt.Timestamp)
                .FirstOrDefault();
            if (stalled is not null && PlanetCommandPrompt.IsMatch(stalled.Text))
            {
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Lifting off from a stalled planet prompt '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult liftOff = await submitCommand("Q", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!liftOff.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the planet lift-off: {liftOff.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text, @"^\s*\[Pause\]", RegexOptions.IgnoreCase))
            {
                // A pause only accepts "continue".
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Continuing a stalled pause '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult resume = await submitCommand(string.Empty, true).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!resume.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the pause continue: {resume.Message}");
                }
                return;
            }
            if (stalled is not null && (KeyTiming.TowQuestionExit(stalled.Text) ?? KeyTiming.EvilQuestionExit(stalled.Text)) is { } towExit)
            {
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Leaving stalled question '{stalled.Text.Trim()}' with {towExit}.\n");
                MtcRpcActionResult leaveTow = await submitCommand(towExit, towExit is "Q" or "").WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!leaveTow.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the question exit: {leaveTow.Message}");
                }
                return;
            }
            if (stalled is not null && stalled.Text.Contains("construct one?", StringComparison.OrdinalIgnoreCase))
            {
                // The citadel build offer left open when its answer was lost (2026-12-18 18:37: the CEO sat at it for 20
                // minutes while every back-out sent a Q the question ignores). N declines it; the next visit asks again.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Declining stalled citadel build offer '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult decline = await submitCommand("N", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!decline.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the citadel offer decline: {decline.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text, @"Enter your choice \[[A-Z]\] \?"))
            {
                // The port/StarDock menu (<A>ttack, <S>tarDock, <T>rade, <Q>uit) lists Q above its prompt.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Quitting stalled port menu '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult quitMenu = await submitCommand("Q", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!quitMenu.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the port-menu quit: {quitMenu.Message}");
                }
                return;
            }
            if (stalled is not null && stalled.Text.Contains("<Hardware Emporium>", StringComparison.OrdinalIgnoreCase))
            {
                // Observed 2026-12-06: a purchase left 05 inside the Emporium menu; Q leaves it (the StarDock prompt is backed out next).
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Leaving stalled Hardware Emporium '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult leave = await submitCommand("Q", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!leave.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the Emporium quit: {leave.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text, @"\(Q=Quit\)|Choose which ship to beam", RegexOptions.IgnoreCase))
            {
                // Observed 2026-12-07: a restart cut a transport dialog short and 03 sat at "Choose which ship to beam to (Q=Quit)" for 20+ minutes.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Quitting stalled menu '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult menuQuit = await submitCommand("Q", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!menuQuit.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the menu quit: {menuQuit.Message}");
                }
                return;
            }
            if (stalled is not null && stalled.Text.Contains("Stop in this sector", StringComparison.OrdinalIgnoreCase))
            {
                // A script's express move paused at a sector; stop here (as plain movement does).
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Stopping at the sector for stalled prompt '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult stop = await submitCommand("Y", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!stop.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the stop-in-sector answer: {stop.Message}");
                }
                return;
            }
            if (stalled is not null && stalled.Text.Contains("Shutdown Autopilot and stay here", StringComparison.OrdinalIgnoreCase))
            {
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Shutting down the stalled autopilot '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult stay = await submitCommand("Y", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!stay.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the autopilot shutdown: {stay.Message}");
                }
                return;
            }
            if (stalled is not null && stalled.Text.Contains("Engage the Autopilot", StringComparison.OrdinalIgnoreCase))
            {
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Declining stalled autopilot prompt '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult decline = await submitCommand("N", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!decline.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the autopilot decline: {decline.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.Match(stalled.Text, @"Your offer \[(?<price>[\d,]+)\]\s*\?", RegexOptions.IgnoreCase) is { Success: true } offer)
            {
                // A haggle the World Trade script stopped answering (corp-b 02, 2026-12-22 15:32: "Your offer [4,298] ?" sat for over
                // nine minutes and every back-out sent nothing). The port's own price ends the trade.
                string price = offer.Groups["price"].Value.Replace(",", string.Empty, StringComparison.Ordinal);
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Accepting the port's price at stalled haggle '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult accept = await submitCommand(price, true).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!accept.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the haggle answer: {accept.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text, @"How many holds of [^\r\n]+ do you want to (?:buy|sell)", RegexOptions.IgnoreCase))
            {
                // The trade quantity question left open: 0 trades nothing and leaves the port.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Trading nothing at stalled quantity question '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult none = await submitCommand("0", true).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!none.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the trade-quantity answer: {none.Message}");
                }
                return;
            }
            if (stalled is not null && CombatWavePrompt.IsMatch(stalled.Text))
            {
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Answering stalled fighter-count prompt '{stalled.Text.Trim()}' with 0.\n");
                MtcRpcActionResult none = await submitCommand("0", true).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!none.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the fighter-count answer: {none.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text, @"Which\s+Sector\s*(?:\[\s*\d+\s*\]\s*)?\?", RegexOptions.IgnoreCase))
            {
                // A move question left open (01 on 2026-12-11 07:19 and 04 at 08:02: "MoveSector" sat unanswered, nothing was sent, and the game
                // dropped the session on its idle timeout four minutes later). An empty line leaves it.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Leaving stalled move question '{stalled.Text.Trim()}' with an empty line.\n");
                MtcRpcActionResult leaveMove = await submitCommand(string.Empty, true).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!leaveMove.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the move-question exit: {leaveMove.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text, @"engage the TransWarp drive\s*\?", RegexOptions.IgnoreCase))
            {
                // An unanswered TransWarp confirmation (03, 2026-12-12 00:07: 250+ s): N declines it.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Declining stalled TransWarp question '{stalled.Text.Trim()}' with N.\n");
                MtcRpcActionResult declineWarp = await submitCommand("N", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!declineWarp.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the TransWarp decline: {declineWarp.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text, @"\(L\)eave or \(T\)ake Colonists\?", RegexOptions.IgnoreCase))
            {
                // A colonist question left open when the planet routine failed at Terra for lack of holds: 03 sat on it for 25+ minutes
                // (2026-12-11 14:11-14:36). Q leaves it, as the prompt itself offers.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Leaving stalled colonist question '{stalled.Text.Trim()}' with Q.\n");
                MtcRpcActionResult leaveColonists = await submitCommand("Q", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!leaveColonists.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the colonist-question exit: {leaveColonists.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text,
                    // "What is the destination sector?" left open after a script stopped (corp-b's CEO, 2026-12-21: 20+ minutes).
                    @"Which Trader \?|Who do you want to send a message to|Sub-space radio|Federation comm-link|\[<ENTER> for multiple lines\]|What is the destination sector\?",
                    RegexOptions.IgnoreCase))
            {
                // A message dialog opened by stray keys (observed 2026-11-29 09:06: "Which Trader ? (Full or Partial Name) - dV"
                // sat open until the server's idle kick and the HoloShip was lost in space). An empty line cancels it.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Cancelling stalled message prompt '{stalled.Text.Trim()}'.\n");
                MtcRpcActionResult cancel = await submitCommand(string.Empty, true).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!cancel.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the message-prompt cancel: {cancel.Message}");
                }
                return;
            }
            if (stalled is not null && stalled.Text.Contains("initiate construction on this port", StringComparison.OrdinalIgnoreCase))
            {
                // A port build question left open after the dialog backed out (corp-b's CEO, 2026-12-21): decline it.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Declining stalled port construction '{stalled.Text.Trim()}' with N.\n");
                MtcRpcActionResult declineBuild = await submitCommand("N", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!declineBuild.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the port construction decline: {declineBuild.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text, @"\(Y/N\)\s*\[N\]\s*\??\s*$", RegexOptions.IgnoreCase))
            {
                // Any yes/no question whose default is No: N is the default, so it starts nothing ("Do you wish to clear some
                // avoids? (Y/N) [N]" held corp-b's CEO for 20+ minutes, 2026-12-21).
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Answering stalled question '{stalled.Text.Trim()}' with its default N.\n");
                MtcRpcActionResult declineDefault = await submitCommand("N", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!declineDefault.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the default-No answer: {declineDefault.Message}");
                }
                return;
            }
            if (stalled is not null && stalled.Text.Contains("Still interested", StringComparison.OrdinalIgnoreCase))
            {
                // A ship sale offer nobody answered: decline it; a pod sale is tried again from the start.
                MtcRpcActionResult declineSale = await submitCommand("N", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!declineSale.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the sale decline: {declineSale.Message}");
                }
                return;
            }
            if (stalled is not null && stalled.Text.Contains("make this jump blind", StringComparison.OrdinalIgnoreCase))
            {
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Declining a stalled blind TransWarp '{stalled.Text.Trim()}'." + "\n");
                MtcRpcActionResult declineJump = await submitCommand("N", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!declineJump.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the blind-jump decline: {declineJump.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text, @"(?:Computer|Corporate)\s+command\s*\[\s*TL\s*=", RegexOptions.IgnoreCase))
            {
                // A routine left the Computer or Corporate menu open: Q returns to the Command prompt.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Leaving stalled sub-menu '{stalled.Text.Trim()}' with Q.\n");
                MtcRpcActionResult leaveMenu = await submitCommand("Q", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!leaveMenu.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the sub-menu quit: {leaveMenu.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text,
                    @"How many credits do you want to (?:deposit|withdraw)|How (?:much|many) .*\?\s*\([\d,]*\)\s*$",
                    RegexOptions.IgnoreCase))
            {
                // An amount question left open (corp-b 02 and 03 at "How many credits do you want to deposit? (0)" for
                // over an hour, 2026-12-21, after a bank dialog under a fighter-report flood). Zero answers it harmlessly;
                // the menu it returns to is left with Q on the next pass.
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Answering stalled amount question '{stalled.Text.Trim()}' with 0.\n");
                MtcRpcActionResult zero = await submitCommand("0", true).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!zero.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the amount answer: {zero.Message}");
                }
                return;
            }
            if (stalled is not null && Regex.IsMatch(stalled.Text, @"^\s*Choice \?\s*$", RegexOptions.IgnoreCase) &&
                (getRecentServerLines?.Invoke() ?? []).TakeLast(12).Any(line =>
                    line.Text.Contains("or Q to quit", StringComparison.OrdinalIgnoreCase)))
            {
                // A boxed menu whose quit key is on the line above its "Choice ?" ("Choose 1, 2, 3 or Q to quit", the port
                // upgrade menu): corp-a's CEO sat there 12+ minutes while the watchdog saw no quit key (2026-12-24 10:28).
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Leaving stalled boxed menu '{stalled.Text.Trim()}' with Q.\n");
                MtcRpcActionResult leaveBox = await submitCommand("Q", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!leaveBox.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the boxed menu quit: {leaveBox.Message}");
                }
                return;
            }
            if (stalled is not null && StarDockAreaPrompt.IsMatch(stalled.Text))
            {
                // StarDock's own menus (Shipyards, Hardware, StarDock "Where to?") take Q without listing it on the
                // prompt line (observed 2026-11-28: three ships sat at "<Shipyards> Your option (?) ?" for minutes).
                TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Leaving stalled StarDock menu '{stalled.Text.Trim()}' with Q.\n");
                MtcRpcActionResult leave = await submitCommand("Q", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!leave.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the StarDock menu quit: {leave.Message}");
                }
                return;
            }
            if (stalled is null || IsCommandPromptText(stalled) || StalledPrompts.WayOut(stalled.Text) is not { } wayOut)
            {
                // Nothing to back out of (often the Command prompt itself); the caller reprocesses the prompt.
                TWXProxy.Core.GlobalModules.DebugLog(
                    $"[Watchdog] No way out known for stalled prompt '{(stalled?.Text ?? string.Empty).Trim()}'; nothing sent.\n");
                return;
            }

            TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Backing out of stalled menu '{stalled.Text.Trim()}' with {wayOut.Key}.\n");
            MtcRpcActionResult quit = await submitCommand(wayOut.Key, wayOut.Enter).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!quit.Success)
            {
                throw new InvalidOperationException($"MTC rejected the menu back-out: {quit.Message}");
            }
            return;
        }

        if (request.Command == GameCommand.DeclineWarpConfirmation)
        {
            if (request.TargetSector is not null || request.Product is not null)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            await DeclineWarpConfirmationAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Command == GameCommand.ContinuePausePrompt)
        {
            if (request.TargetSector is not null || request.Product is not null)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            EnsureLatestPromptIsPause();
            MtcRpcActionResult pauseResult = await submitCommand(string.Empty, true)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!pauseResult.Success)
            {
                throw new InvalidOperationException($"MTC rejected continuing the pause prompt: {pauseResult.Message}");
            }

            return;
        }

        if (request.Command == GameCommand.PlotCourseToSector)
        {
            if (request.TargetSector is null ||
                request.TargetSector.Value is <= 0 or > 65535 ||
                request.Product is not null)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            await PlotCourseToSectorAsync(request.TargetSector.Value, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (request.Command == GameCommand.TradeAtCurrentPort)
        {
            if (request.TargetSector is not null || request.Product is not { } product)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }

            await StartPortTradeAsync(
                product,
                request.SellingExistingCargo,
                request.FollowUpBuyProduct,
                request.AvailableCredits,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Command == GameCommand.RequestShipInformation &&
            request.TargetSector is null &&
            request.Product is null)
        {
            await RefreshShipInformationAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Command == GameCommand.DeployOneFighterAtCurrentSector)
        {
            if (request.TargetSector is not > 0 ||
                request.Product is not null ||
                request.ExpectedShipFighterCount is not >= 2)
            {
                throw new ArgumentOutOfRangeException(nameof(request));
            }
            if (request.CurrentSectorIsFederationSpace is not false)
            {
                throw new InvalidOperationException(
                    "A prerequisite fighter cannot be deployed unless fresh sector data confirms the current sector is outside FedSpace.");
            }

            await DeployOneFighterAtCurrentSectorAsync(
                request.TargetSector.Value,
                request.ExpectedShipFighterCount.Value,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        DateTimeOffset? autopilotDeclineSubmittedAt =
            request.Command == GameCommand.DeclineAutopilotEngagement
                ? DateTimeOffset.UtcNow
                : null;
        string command = request.Command switch
        {
            GameCommand.DisplayCurrentSector when request.TargetSector is null && request.Product is null => "D",
            GameCommand.FindStarDockSector when request.TargetSector is null && request.Product is null => "V",
            GameCommand.StopAtCurrentSector when request.TargetSector is null && request.Product is null => "Y",
            GameCommand.DeclineAutopilotEngagement when request.TargetSector is null && request.Product is null => "N",
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        };

        bool appendEnter = request.Command is not GameCommand.RequestShipInformation and
            not GameCommand.DisplayCurrentSector and
            not GameCommand.FindStarDockSector and
            not GameCommand.StopAtCurrentSector and
            not GameCommand.DeclineAutopilotEngagement;
        if (request.Command is GameCommand.DisplayCurrentSector or GameCommand.FindStarDockSector)
        {
            _displaySentAt = DateTimeOffset.UtcNow;
        }
        MtcRpcActionResult result = await submitCommand(command, appendEnter)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the agent command: {result.Message}");
        }

        if (autopilotDeclineSubmittedAt is { } declineSubmittedAt)
        {
            await WaitForAutopilotDeclineCompletionAsync(
                declineSubmittedAt,
                cancellationToken).ConfigureAwait(false);
        }

    }

    public async Task<bool> RefreshShipInformationIfAtCommandPromptAsync(
        string currentAgentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        if (!isAtCommandPrompt())
        {
            return false;
        }
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "Ship-status refresh is disabled until MTC action approval is enabled.");
        }

        await RefreshShipInformationAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private DateTimeOffset? _displaySentAt;

    /// <summary>Lets the answer to a display just asked for arrive before the next command starts (nobody waits for it when it is sent).</summary>
    private async Task WaitForDisplayAnswerAsync(CancellationToken cancellationToken)
    {
        if (_displaySentAt is not { } sentAt)
        {
            return;
        }
        while (DateTimeOffset.UtcNow - sentAt < TimeSpan.FromSeconds(1.5) &&
               !KeyTiming.CommandAnswered(GetRecentPromptObservations().Select(prompt => (prompt.Timestamp, prompt.Text)), sentAt))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken).ConfigureAwait(false);
        }
        _displaySentAt = null;
    }

    private async Task RefreshShipInformationAsync(CancellationToken cancellationToken)
    {
        if (!isAtCommandPrompt())
        {
            throw new InvalidOperationException(
                "A ship-status refresh requires the TradeWars Command prompt.");
        }
        Func<IReadOnlyList<MtcServerPrompt>> getServerLines = getRecentServerLines ??
            throw new InvalidOperationException(
                "MTC does not provide recent server lines required to verify quick-status completion.");

        await SubmitAndWaitForCommandAsync(
            "I",
            "ship-information refresh",
            cancellationToken).ConfigureAwait(false);

        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult quickStatsResult = await submitCommand("\x11/", false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!quickStatsResult.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the fixed quick-status request: {quickStatsResult.Message}");
        }

        await WaitForQuickStatsCompletionAsync(submittedAt, getServerLines, cancellationToken)
            .ConfigureAwait(false);

        await SubmitAndWaitForCommandAsync(
            "I",
            "final ship-information refresh",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task DeployOneFighterAtCurrentSectorAsync(
        int expectedSector,
        int expectedShipFighterCount,
        CancellationToken cancellationToken)
    {
        if (!isAtCommandPrompt())
        {
            throw new InvalidOperationException(
                "A StarDock prerequisite fighter deployment requires the TradeWars Command prompt.");
        }

        Func<IReadOnlyList<MtcServerPrompt>> getServerLines = getRecentServerLines ??
            throw new InvalidOperationException(
                "MTC cannot verify a prerequisite fighter deployment without recent server lines.");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        IReadOnlyList<MtcServerPrompt> recentPrompts = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now)
            .OrderByDescending(prompt => prompt.Timestamp)
            .ToArray();
        MtcServerPrompt? latestPrompt = recentPrompts.FirstOrDefault();
        MtcServerPrompt? latestSectorPrompt = recentPrompts.FirstOrDefault(prompt =>
            CommandSectorPrompt.IsMatch(prompt.Text));
        Match currentCommand = latestSectorPrompt is not null
            ? CommandSectorPrompt.Match(latestSectorPrompt.Text)
            : Match.Empty;
        bool latestPromptIsCommand =
            latestPrompt is not null &&
            TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(
                latestPrompt.Text,
                out string latestPromptSurface) &&
            string.Equals(latestPromptSurface, "Command", StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<MtcServerPrompt> recentServerLines = getServerLines();
        if (latestPrompt is null ||
            now - latestPrompt.Timestamp > MaximumPromptAge ||
            !latestPromptIsCommand ||
            latestSectorPrompt is null ||
            now - latestSectorPrompt.Timestamp > MaximumPromptAge ||
            !currentCommand.Success ||
            !int.TryParse(
                currentCommand.Groups["sector"].Value,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int currentSector) ||
            currentSector != expectedSector ||
            expectedShipFighterCount < 2)
        {
            throw new InvalidOperationException(
                "A one-fighter deployment requires a fresh Command prompt in the expected StarDock sector and at least two verified ship fighters.");
        }

        if (!IsFreshNonFederationSectorDisplay(
                recentServerLines,
                expectedSector,
                latestSectorPrompt!.Timestamp,
                now))
        {
            throw new InvalidOperationException(
                "A one-fighter deployment requires fresh sector-display evidence proving the sector is outside FedSpace; no input was sent.");
        }

        DateTimeOffset menuSubmittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult menuResult = await submitCommand("F", false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!menuResult.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the fixed StarDock fighter-menu request: {menuResult.Message}");
        }

        await WaitForFighterDeploymentQuantityPromptAsync(
            menuSubmittedAt,
            getServerLines,
            cancellationToken).ConfigureAwait(false);

        DateTimeOffset deploymentSubmittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult deploymentResult = await submitCommand("1", true)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!deploymentResult.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the one-fighter StarDock deployment: {deploymentResult.Message}");
        }

        await WaitForCommandAfterMovementResponseAsync(
            deploymentSubmittedAt,
            "one-fighter StarDock deployment",
            cancellationToken).ConfigureAwait(false);

        DateTimeOffset statusRefreshAt = DateTimeOffset.UtcNow;
        await RefreshShipInformationAsync(cancellationToken).ConfigureAwait(false);
        int? refreshedFighterCount = getServerLines()
            .Where(line => line.Timestamp >= statusRefreshAt)
            .Select(line => TryParseShipFighterCount(line.Text))
            .LastOrDefault(count => count is not null);
        if (refreshedFighterCount != expectedShipFighterCount - 1)
        {
            throw new InvalidOperationException(
                $"The one-fighter StarDock deployment was not verified: expected {expectedShipFighterCount - 1} ship fighters after deployment, observed {refreshedFighterCount?.ToString(CultureInfo.InvariantCulture) ?? "no fresh fighter count"}.");
        }

        DateTimeOffset sectorRefreshAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult sectorRefreshResult = await submitCommand("D", false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!sectorRefreshResult.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the StarDock sector refresh after fighter deployment: {sectorRefreshResult.Message}");
        }

        await WaitForCommandAfterMovementResponseAsync(
            sectorRefreshAt,
            "StarDock sector refresh after fighter deployment",
            cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitForFighterDeploymentQuantityPromptAsync(
        DateTimeOffset submittedAt,
        Func<IReadOnlyList<MtcServerPrompt>> getServerLines,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + StarDockPromptTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool quantityPromptObserved =
                getServerLines().Any(line =>
                    line.Timestamp >= submittedAt &&
                    FighterDeploymentQuantityPrompt.IsMatch(line.Text)) ||
                GetRecentPromptObservations().Any(prompt =>
                    prompt.Timestamp >= submittedAt &&
                    FighterDeploymentQuantityPrompt.IsMatch(prompt.Text));
            if (quantityPromptObserved)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                .ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"MTC did not observe the fighter-count prompt within {StarDockPromptTimeout.TotalSeconds:N0} seconds; no deployment quantity was sent.");
    }

    private static bool IsFreshNonFederationSectorDisplay(
        IReadOnlyList<MtcServerPrompt> recentServerLines,
        int expectedSector,
        DateTimeOffset commandPromptAt,
        DateTimeOffset now)
    {
        MtcServerPrompt? sectorLine = recentServerLines
            .Where(line =>
                line.Timestamp <= commandPromptAt &&
                line.Timestamp <= now &&
                now - line.Timestamp <= MaximumPromptAge)
            .OrderByDescending(line => line.Timestamp)
            .FirstOrDefault(line =>
            {
                Match match = SectorDisplayLine.Match(line.Text);
                return match.Success &&
                    int.TryParse(
                        match.Groups["sector"].Value,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out int sector) &&
                    sector == expectedSector;
            });
        if (sectorLine is null)
        {
            return false;
        }

        Match sectorMatch = SectorDisplayLine.Match(sectorLine.Text);
        string constellation = sectorMatch.Groups["constellation"].Value.Trim();
        if (string.IsNullOrWhiteSpace(constellation) ||
            constellation.StartsWith("???", StringComparison.OrdinalIgnoreCase) ||
            constellation.Contains("uncharted", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        MtcServerPrompt? beaconLine = recentServerLines
            .Where(line =>
                line.Timestamp >= sectorLine.Timestamp &&
                line.Timestamp <= commandPromptAt &&
                line.Timestamp <= now &&
                now - line.Timestamp <= MaximumPromptAge)
            .OrderByDescending(line => line.Timestamp)
            .FirstOrDefault(line => BeaconDisplayLine.IsMatch(line.Text));
        if (beaconLine is null)
        {
            return false;
        }

        string beacon = BeaconDisplayLine.Match(beaconLine.Text).Groups["beacon"].Value;
        return !constellation.Contains("Federation", StringComparison.OrdinalIgnoreCase) &&
            !beacon.Contains("FedSpace", StringComparison.OrdinalIgnoreCase) &&
            !beacon.Contains("FedLaw Enforced", StringComparison.OrdinalIgnoreCase);
    }

    private static int? TryParseShipFighterCount(string line)
    {
        Match match = ShipFighterCountLine.Match(line);
        return match.Success &&
               int.TryParse(
                   match.Groups["count"].Value,
                   NumberStyles.AllowThousands,
                   CultureInfo.InvariantCulture,
                   out int count)
            ? count
            : null;
    }

    private async Task SubmitAndWaitForCommandAsync(
        string input,
        string purpose,
        CancellationToken cancellationToken)
    {
        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult result = await submitCommand(input, false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the fixed {purpose}: {result.Message}");
        }

        await WaitForCommandAfterMovementResponseAsync(
            submittedAt,
            purpose,
            cancellationToken).ConfigureAwait(false);
    }

    private static readonly Regex QuickStatsShipField = new(@"^\s*Ship\s+\d+\s+\w+\s*$", RegexOptions.Compiled);

    private async Task WaitForQuickStatsCompletionAsync(
        DateTimeOffset submittedAt,
        Func<IReadOnlyList<MtcServerPrompt>> getServerLines,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + QuickStatsTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The last quick-stats field is "Ship N Xxx". Longer stat lines (an Imperial with a Planet Scanner and
            // Psychic Probe) wrap it onto a line of its own without the separator.
            if (getServerLines().Any(line =>
                    line.Timestamp >= submittedAt &&
                    (line.Text.Contains('\u00B3') && line.Text.Contains("Ship ", StringComparison.Ordinal) ||
                     QuickStatsShipField.IsMatch(line.Text))))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                .ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"MTC did not observe the terminal quick-status line within {QuickStatsTimeout.TotalSeconds:N0} seconds.");
    }

    private async Task MoveToSectorAsync(
        int targetSector,
        CancellationToken cancellationToken,
        Action<MovementPhase>? observe = null,
        bool enterAvoided = false)
    {
        if (!await KeyTiming.WithinAsync(isAtCommandPrompt, KeyTiming.PromptGrace, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "A sector move requires the TradeWars Command prompt.");
        }

        await WaitForDisplayAnswerAsync(cancellationToken).ConfigureAwait(false);
        DateTimeOffset moveCommandSubmittedAt = DateTimeOffset.UtcNow;
        observe?.Invoke(MovementPhase.MoveKeyAttempted);
        MtcRpcActionResult moveResult = await submitCommand("M", false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!moveResult.Success)
        {
            observe?.Invoke(MovementPhase.MoveKeyRejected);
            throw new InvalidOperationException(
                $"MTC rejected the move command: {moveResult.Message}");
        }

        observe?.Invoke(MovementPhase.MoveKeyAccepted);
        await WaitForMoveSectorPromptAsync(
            moveCommandSubmittedAt,
            cancellationToken).ConfigureAwait(false);

        observe?.Invoke(MovementPhase.SectorPromptObserved);
        DateTimeOffset targetSubmittedAt = DateTimeOffset.UtcNow;
        observe?.Invoke(MovementPhase.TargetAttempted);
        MtcRpcActionResult targetResult = await submitCommand(
                targetSector.ToString(CultureInfo.InvariantCulture),
                true)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!targetResult.Success)
        {
            observe?.Invoke(MovementPhase.TargetRejected);
            throw new InvalidOperationException(
                $"MTC rejected the movement destination: {targetResult.Message}");
        }

        observe?.Invoke(MovementPhase.TargetAccepted);
        await PreventMultiHopMovementAsync(
            targetSubmittedAt,
            cancellationToken, targetSector, enterAvoided).ConfigureAwait(false);
    }

    private async Task WaitForMoveSectorPromptAsync(
        DateTimeOffset submittedAt,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + StarDockPromptTimeout;
        DateTimeOffset lastPromptAt = submittedAt.AddTicks(-1);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (getRecentServerLines?.Invoke().Any(line =>
                    line.Timestamp >= submittedAt && LLMSurvivingProxyAgent.Core.InterdictorText.HoldsShip(line.Text)) == true)
            {
                throw new InvalidOperationException(LLMSurvivingProxyAgent.Core.InterdictorText.HeldMessage);
            }
            MtcServerPrompt? prompt = GetRecentPromptObservations()
                .Where(candidate =>
                    candidate.Timestamp >= submittedAt &&
                    candidate.Timestamp > lastPromptAt)
                .OrderBy(candidate => candidate.Timestamp)
                .FirstOrDefault();
            if (prompt is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            lastPromptAt = prompt.Timestamp;
            if (MoveSectorPrompt.IsMatch(prompt.Text) ||
                TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(
                    prompt.Text,
                    out string moveSurface) &&
                string.Equals(moveSurface, "MoveSector", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(
                    prompt.Text,
                    out string surface) &&
                (string.Equals(surface, "AutopilotConfirmation", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(surface, "StopInSector", StringComparison.OrdinalIgnoreCase)))
            {
                await AbortActionForMovementPromptAsync(
                    "sector movement",
                    surface,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException(
            $"MTC did not observe the movement destination prompt within {StarDockPromptTimeout.TotalSeconds:N0} seconds.");
    }

    private async Task StartPortTradeAsync(
        TradeProduct requestedProduct,
        bool sellingExistingCargo,
        TradeProduct? followUpBuyProduct,
        long? availableCredits,
        CancellationToken cancellationToken)
    {
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PortTrade] Starting request product={requestedProduct} sellingExistingCargo={sellingExistingCargo} followUpBuyProduct={followUpBuyProduct?.ToString() ?? "none"} availableCredits={availableCredits?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.\n");

        DateTimeOffset now = DateTimeOffset.UtcNow;
        MtcServerPrompt? latestPrompt = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        bool hasFreshCommandPrompt = latestPrompt is not null &&
            now - latestPrompt.Timestamp <= MaximumPromptAge &&
            TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(
                latestPrompt.Text,
                out string promptSurface) &&
            string.Equals(promptSurface, "Command", StringComparison.OrdinalIgnoreCase);
        if (!isAtCommandPrompt() || !hasFreshCommandPrompt)
        {
            throw new InvalidOperationException(
                "A port trade requires a fresh TradeWars Command prompt; no trade input was sent.");
        }

        await WithNativeHaggleSuppressedAsync(async () =>
        {
            DateTimeOffset portCommandSubmittedAt = DateTimeOffset.UtcNow;
            await SubmitPortTradeKeyAsync("P", cancellationToken).ConfigureAwait(false);
            await WaitForPortChoicePromptAsync(
                portCommandSubmittedAt,
                cancellationToken).ConfigureAwait(false);

            DateTimeOffset tradeSubmittedAt = DateTimeOffset.UtcNow;
            await SubmitPortTradeKeyAsync("T", cancellationToken).ConfigureAwait(false);
            await CompletePortTradeAsync(
                tradeSubmittedAt,
                requestedProduct,
                sellingExistingCargo,
                followUpBuyProduct,
                availableCredits,
                cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    // For dialogs that answer port quotes themselves ("Your offer" -> Enter): with native haggling on, both answered
    // and the engine's leftover bid reached the Command prompt as a sector number (observed 2026-11-25 on a Fuel Ore
    // purchase: "391" after the trade). Suspends native haggling until disposed.
    private IDisposable SuspendNativeHaggleForDialog(string description)
    {
        if (!isNativeHaggleEnabled())
        {
            return NoOpDisposable.Instance;
        }
        if (setNativeHaggleEnabled is null)
        {
            throw new InvalidOperationException(
                $"{description} answers port quotes itself, and native haggling cannot be suspended.");
        }
        setNativeHaggleEnabled(false);
        return new ActionDisposable(() =>
        {
            if (!isNativeHaggleEnabled())
            {
                setNativeHaggleEnabled(true);
            }
        });
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose()
        {
        }
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;
        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }

    private async Task WithNativeHaggleSuppressedAsync(Func<Task> tradeAction)
    {
        bool wasEnabled = isNativeHaggleEnabled();
        if (wasEnabled && setNativeHaggleEnabled is null)
        {
            throw new InvalidOperationException(
                "A port trade cannot run while native haggling is enabled without a way to suspend it.");
        }

        try
        {
            if (wasEnabled)
            {
                setNativeHaggleEnabled!(false);
                if (isNativeHaggleEnabled())
                {
                    throw new InvalidOperationException(
                        "A port trade was not started because native haggling could not be disabled.");
                }
            }

            await tradeAction().ConfigureAwait(false);
        }
        finally
        {
            if (wasEnabled && !isNativeHaggleEnabled())
            {
                setNativeHaggleEnabled!(true);
            }
        }
    }

    private async Task WaitForPortChoicePromptAsync(
        DateTimeOffset submittedAt,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + StarDockPromptTimeout;
        DateTimeOffset lastPromptAt = submittedAt.AddTicks(-1);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MtcServerPrompt? prompt = GetRecentPromptObservations()
                .Where(candidate =>
                    candidate.Timestamp >= submittedAt &&
                    candidate.Timestamp > lastPromptAt)
                .OrderBy(candidate => candidate.Timestamp)
                .FirstOrDefault();
            if (prompt is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            lastPromptAt = prompt.Timestamp;
            if (TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(
                    prompt.Text,
                    out string surface) &&
                (string.Equals(surface, "AutopilotConfirmation", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(surface, "StopInSector", StringComparison.OrdinalIgnoreCase)))
            {
                await AbortActionForMovementPromptAsync(
                    "port trade",
                    surface,
                    cancellationToken).ConfigureAwait(false);
            }

            if (PortChoicePrompt.IsMatch(prompt.Text))
            {
                return;
            }
        }

        throw new TimeoutException(
            $"MTC did not observe the port trade choice prompt within {StarDockPromptTimeout.TotalSeconds:N0} seconds.");
    }

    private async Task SubmitPortTradeKeyAsync(
        string input,
        CancellationToken cancellationToken)
    {
        MtcRpcActionResult result = await submitCommand(input, false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the port trade menu input: {result.Message}");
        }
    }

    private async Task ExitNavPointSelectionAsync(CancellationToken cancellationToken)
    {
        EnsureCurrentNavPointSelectionPrompt();
        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult result = await submitCommand("Q", true)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the NavPoint selection exit: {result.Message}");
        }

        await WaitForNavPointSelectionExitAsync(submittedAt, cancellationToken)
            .ConfigureAwait(false);
    }

    private void EnsureCurrentNavPointSelectionPrompt()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MtcServerPrompt? latestPrompt = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        if (latestPrompt is null ||
            now - latestPrompt.Timestamp > MaximumPromptAge ||
            !TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latestPrompt.Text, out string surface) ||
            !string.Equals(surface, "NavPointSelection", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "NavPoint selection was not exited because the latest live prompt is not a fresh NavPoint selection.");
        }
    }

    private async Task WaitForNavPointSelectionExitAsync(
        DateTimeOffset submittedAt,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.Add(MovementPromptCompletionTimeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MtcServerPrompt? prompt = GetRecentPromptObservations()
                .Where(candidate => candidate.Timestamp >= submittedAt)
                .OrderBy(candidate => candidate.Timestamp)
                .FirstOrDefault();
            if (prompt is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            if (TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string surface) &&
                string.Equals(surface, "Command", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out surface) ||
                !string.Equals(surface, "NavPointSelection", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"NavPoint selection exit did not return to Command; the latest prompt is '{surface}'.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                .ConfigureAwait(false);
        }

        throw new TimeoutException(
            "MTC did not observe the TradeWars Command prompt after exiting NavPoint selection.");
    }

    internal static bool TryParsePortTradeQuantityPrompt(
        string prompt,
        out TradeProduct product,
        out bool sellingExistingCargo,
        out int maximumQuantity)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        Match match = PortTradeQuantityPrompt.Match(prompt);
        product = match.Success && Enum.TryParse(
            match.Groups["product"].Value.Replace(" ", string.Empty, StringComparison.Ordinal),
            ignoreCase: true,
            out product)
            ? product
            : default;
        sellingExistingCargo = match.Success &&
            string.Equals(match.Groups["action"].Value, "sell", StringComparison.OrdinalIgnoreCase);
        maximumQuantity = match.Success &&
            int.TryParse(
                match.Groups["quantity"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int parsedQuantity)
            ? parsedQuantity
            : 0;
        return match.Success && Enum.IsDefined(product) && maximumQuantity >= 0;
    }

    private SectorAssaultOrder? _sectorAssault;

    /// <summary>Orders the next rival-fighter encounter fought rather than paid or fled (see IAutonomousCombatOperations).</summary>
    public void ArmSectorAssault(string agentId, int sector, int maxWave, double minRatio, TimeSpan validFor)
    {
        ValidateAgentId(agentId);
        _sectorAssault = new SectorAssaultOrder(sector, Math.Max(1, maxWave), Math.Max(1.0, minRatio), DateTimeOffset.UtcNow + validFor);
    }

    private (long Ours, long Theirs)? LatestFighterOdds(DateTimeOffset since)
    {
        foreach (MtcServerPrompt line in (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= since).Reverse())
        {
            if (CombatOddsLine.Match(line.Text) is { Success: true } odds &&
                ParseCombatNumber(odds.Groups["ours"].Value) is { } ours && ParseCombatNumber(odds.Groups["theirs"].Value) is { } theirs)
            {
                return (ours, theirs);
            }
        }
        return null;
    }

    /// <summary>
    /// Answers the "Option? (A,D,I,R,P,S,?)" prompt shown on entering a sector guarded by another player's fighters:
    /// pays a toll when one is offered (cheap, no combat), otherwise retreats to the previous sector. Attacks only alien
    /// guards at overwhelming odds, or the guards of the one sector an assault order names.
    /// A Y/N confirmation after the choice is accepted; the method returns at the next Command prompt.
    /// </summary>
    private async Task ResolveFighterEncounterAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now < _tollWaitUntil)
        {
            // Typing nothing: every retreat costs a fighter.
            throw new InvalidOperationException($"Waiting at the toll, as the CEO decided, until {_tollWaitUntil.ToUniversalTime():HH:mm} UTC.");
        }
        MtcServerPrompt[] prompts = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now)
            .OrderBy(prompt => prompt.Timestamp)
            .ToArray();
        MtcServerPrompt? latestPrompt = prompts.LastOrDefault();
        if (KeyTiming.PromptAfterEncounter(prompts
                .Select(prompt => (prompt.Text, TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string kind) ? kind : null))
                .ToArray()) is { } reached)
        {
            throw new FighterEncounterAnsweredException($"The fighter encounter was already answered; the game is at '{reached}'.");
        }
        bool atEncounter = latestPrompt is not null &&
            TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latestPrompt.Text, out string surface) &&
            string.Equals(surface, "FighterEncounter", StringComparison.OrdinalIgnoreCase);
        if (latestPrompt is null || !atEncounter || now - latestPrompt.Timestamp > MaximumPromptAge)
        {
            throw new InvalidOperationException(
                "The fighter encounter was not answered because the latest live prompt is not a fresh fighter encounter.");
        }

        // The server lists P only when a toll can be paid. Retreating instead looped forever between two sectors
        // that both held Ferrengi toll fighters, losing a fighter each time.
        // The server lists P only when a toll can be paid, and prints "[Toll]" / "pay their toll" with the sector.
        // Look at every recent prompt and line: the latest prompt observation can be the classified surface rather
        // than the raw option list. Retreating instead looped forever between two Ferrengi toll sectors.
        DateTimeOffset tollWindowStart = latestPrompt.Timestamp.AddSeconds(-60);
        // The option list itself, when the prompt shows it, settles it: "Option? (A,D,I,R,S,?)" has no P. Corp-a's CEO sent P
        // there because the sector it had just left showed "(belong to your Corp) [Toll]"; the game ignored the P and the
        // CEO sat until it was dropped, every four minutes (2026-12-23 22:22-22:40). Its own corp's toll fighters never count.
        Match optionList = Regex.Match(latestPrompt.Text, @"Option\?\s*\((?<keys>[A-Z?,]+)\)", RegexOptions.IgnoreCase);
        bool tollOffered = optionList.Success
            ? optionList.Groups["keys"].Value.Split(',').Contains("P", StringComparer.OrdinalIgnoreCase)
            : GetRecentPromptObservations()
                .Concat(getRecentServerLines?.Invoke() ?? [])
                .Where(line => line.Timestamp >= tollWindowStart)
                .Any(line =>
                    line.Text.Contains(",P,S,", StringComparison.OrdinalIgnoreCase) ||
                    (line.Text.Contains("[Toll]", StringComparison.OrdinalIgnoreCase) &&
                     !line.Text.Contains("belong to your Corp", StringComparison.OrdinalIgnoreCase)) ||
                    line.Text.Contains("pay their toll", StringComparison.OrdinalIgnoreCase));
        // Ferrengi or alien guard fighters (never a player's) are cleared when the odds are overwhelming: no toll, and
        // the sector stays open. Anything else pays the toll or retreats as before.
        int? alienGuards = null;
        int? ourFighters = null;
        (string Owner, int Fighters)? raceGuard = null; // the newest sector shown with a race's fighters: the one entered
        foreach (MtcServerPrompt line in (getRecentServerLines?.Invoke() ?? [])
                     .Where(line => line.Timestamp >= tollWindowStart)
                     .Reverse())
        {
            if (ourFighters is null && CombatOddsLine.Match(line.Text) is { Success: true } odds)
            {
                ourFighters = ParseCombatNumber(odds.Groups["ours"].Value);
            }
            if (alienGuards is null && SectorAlienGuardLine.Match(line.Text) is { Success: true } guard)
            {
                alienGuards = ParseCombatNumber(guard.Groups["n"].Value);
            }
            if (raceGuard is null && SectorRaceGuardLine.Match(line.Text) is { Success: true } race &&
                ParseCombatNumber(race.Groups["n"].Value) is { } raceCount)
            {
                raceGuard = (race.Groups["who"].Value, raceCount);
            }
        }
        bool attack = alienGuards is > 0 and { } guards &&
                      ourFighters is { } ours &&
                      ours >= guards * 3L + 2000 &&
                      (latestPrompt.Text.Contains("A,", StringComparison.OrdinalIgnoreCase) ||
                       !latestPrompt.Text.Contains('(', StringComparison.Ordinal));
        if (!attack && raceGuard is { } few && LatestFighterOdds(tollWindowStart) is { } raceOdds && raceOdds.Theirs == few.Fighters &&
            SectorOwners.IsSmallRaceGuard(few.Owner, few.Fighters, raceOdds.Ours))
        {
            attack = true;
            alienGuards = few.Fighters;
            ourFighters = (int)Math.Min(int.MaxValue, raceOdds.Ours);
        }
        // An armed assault on a rival's guard fighters: fight while our fighters stay ahead by the order's ratio, and only in the
        // sector the order names. It is used up here, whatever comes of it: another assault needs another order.
        SectorAssaultOrder? assault = FighterAssault.OrderFor(_sectorAssault,
            (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= tollWindowStart).Select(line => line.Text), DateTimeOffset.UtcNow);
        if (assault is not null)
        {
            _sectorAssault = null;
        }
        int assaultRoundsLeft = 0;
        int assaultWave = 0;
        if (!attack && assault is not null && LatestFighterOdds(tollWindowStart) is { } firstOdds &&
            FighterAssault.Wave(assault, firstOdds.Ours, firstOdds.Theirs) is { } firstWave)
        {
            attack = true;
            assaultWave = firstWave;
            assaultRoundsLeft = 6;
        }
        // Another corporation's toll post: attacked unless the CEOs have a truce (user, 2026-12-28).
        (int Corp, int Fighters)? post = attack || assault is not null
            ? null
            : RivalTolls.Guard((getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= tollWindowStart).Select(line => line.Text));
        TollAnswer? postAnswer = null;
        int postWave = 0;
        int postRoundsLeft = 5;
        if (post is { } standing && LatestFighterOdds(tollWindowStart) is { } postOdds && postOdds.Theirs == standing.Fighters)
        {
            postAnswer = RivalTolls.Answer(RivalTolls.Peace(_trucesTold ? _truceCorps : null, standing.Corp), postOdds.Ours, postOdds.Theirs, tollOffered);
            attack = postAnswer == TollAnswer.Attack;
            postWave = RivalTolls.Wave(postOdds.Ours, postOdds.Theirs);
        }
        string choice = attack ? "A" : postAnswer switch
        {
            TollAnswer.Pay => "P",
            TollAnswer.Retreat => "R",
            _ => tollOffered ? "P" : "R"
        };
        int attackWave = assaultWave > 0 ? assaultWave : attack && postAnswer is not null ? postWave : attack ? SectorOwners.GuardWave(alienGuards!.Value, ourFighters!.Value) : 0;
        string seenPrompt = latestPrompt.Text.Length <= 60 ? latestPrompt.Text : latestPrompt.Text[..60];
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[FighterEncounter] toll={tollOffered} alienGuards={alienGuards?.ToString() ?? "none"} ours={ourFighters?.ToString() ?? "?"} choice={choice} prompt='{seenPrompt}'.\n");

        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult result = await submitCommand(choice, false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException($"MTC rejected the fighter-encounter response: {result.Message}");
        }

        DateTimeOffset deadline = DateTimeOffset.UtcNow + MovementPromptCompletionTimeout;
        DateTimeOffset lastPromptAt = submittedAt.AddTicks(-1);
        int confirmations = 0;
        DateTimeOffset? confirmedAt = null;
        DateTimeOffset? stoppedAt = null;
        bool tollRefused = false;
        int trappedRetreats = 0;
        DateTimeOffset retreatedAt = DateTimeOffset.MaxValue;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MtcServerPrompt? prompt = GetRecentPromptObservations()
                .Where(candidate => candidate.Timestamp >= submittedAt && candidate.Timestamp > lastPromptAt)
                .OrderBy(candidate => candidate.Timestamp)
                .FirstOrDefault();
            if (prompt is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
                continue;
            }

            lastPromptAt = prompt.Timestamp;
            if (TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string nextSurface) &&
                string.Equals(nextSurface, "Command", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (attack && attackWave > 0 && CombatWavePrompt.IsMatch(prompt.Text))
            {
                int wave = attackWave;
                attackWave = 0;
                TWXProxy.Core.GlobalModules.DebugLog($"[FighterEncounter] attacking the guard fighters with {wave}.\n");
                MtcRpcActionResult sent = await submitCommand(wave.ToString(CultureInfo.InvariantCulture), true)
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!sent.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the attack wave: {sent.Message}");
                }
                continue;
            }
            // The rival's guards survived the wave: keep fighting while the odds hold, otherwise fall through to pay or retreat.
            if (attack && assaultRoundsLeft > 0 && attackWave == 0 && assault is not null &&
                TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string assaultSurface) &&
                string.Equals(assaultSurface, "FighterEncounter", StringComparison.OrdinalIgnoreCase))
            {
                assaultRoundsLeft--;
                if (LatestFighterOdds(submittedAt) is { } nowOdds && FighterAssault.Wave(assault, nowOdds.Ours, nowOdds.Theirs) is { } nextWave)
                {
                    attackWave = nextWave;
                    MtcRpcActionResult again = await submitCommand("A", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (!again.Success)
                    {
                        throw new InvalidOperationException($"MTC rejected the assault attack: {again.Message}");
                    }
                    continue;
                }
                assaultRoundsLeft = 0;
            }
            // A toll the ship cannot pay brings the same options back: retreat.
            if (!attack && !tollRefused &&
                TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string unpaidSurface) &&
                string.Equals(unpaidSurface, "FighterEncounter", StringComparison.OrdinalIgnoreCase) &&
                KeyTiming.TollRefused((getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= submittedAt).Select(line => line.Text)))
            {
                tollRefused = true;
                trappedRetreats = 1;
                retreatedAt = DateTimeOffset.UtcNow;
                MtcRpcActionResult retreat = await submitCommand("R", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!retreat.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the retreat from an unpaid toll: {retreat.Message}");
                }
                continue;
            }
            // The retreat from an unpaid toll ran into another post: destroy a token one to get out (RivalTolls.Trapped).
            if (tollRefused && !attack && prompt.Timestamp >= retreatedAt &&
                TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string trappedSurface) &&
                string.Equals(trappedSurface, "FighterEncounter", StringComparison.OrdinalIgnoreCase))
            {
                string[] since = (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= retreatedAt).Select(line => line.Text).ToArray();
                if (RivalTolls.Guard(since) is { } held && LatestFighterOdds(retreatedAt) is { } trapped && trapped.Theirs == held.Fighters)
                {
                    TollAnswer? way = RivalTolls.Trapped(trapped.Ours, trapped.Theirs, since, trappedRetreats);
                    TollVerdict? verdict = await AskTollJudgeAsync(
                        new TollQuestion(held.Corp, trapped.Ours, trapped.Theirs, RivalTolls.Exits(since), trappedRetreats), cancellationToken)
                        .ConfigureAwait(false);
                    deadline = DateTimeOffset.UtcNow + MovementPromptCompletionTimeout; // the model's time is not the game's
                    if (verdict is not null && RivalTolls.Choices(trapped.Ours, trapped.Theirs, trappedRetreats).Contains(verdict.Choice))
                    {
                        if (verdict.Choice == RivalTolls.Wait)
                        {
                            _tollWaitUntil = DateTimeOffset.UtcNow.AddMinutes(10);
                            throw new InvalidOperationException($"The CEO chose to wait at the toll: {verdict.Reason}");
                        }
                        way = verdict.Choice == RivalTolls.Attack ? TollAnswer.Attack : TollAnswer.Retreat;
                    }
                    if (way is null)
                    {
                        continue;
                    }
                    string key = "R";
                    if (way == TollAnswer.Attack)
                    {
                        key = "A";
                        attack = true;
                        attackWave = RivalTolls.Wave(trapped.Ours, trapped.Theirs);
                        TWXProxy.Core.GlobalModules.DebugLog(
                            $"[FighterEncounter] trapped with an unpayable toll: destroying Corp#{held.Corp}'s {held.Fighters} fighter(s).\n");
                    }
                    else
                    {
                        trappedRetreats++;
                        retreatedAt = DateTimeOffset.UtcNow;
                    }
                    MtcRpcActionResult onward = await submitCommand(key, false).WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (!onward.Success)
                    {
                        throw new InvalidOperationException($"MTC rejected the escape from a toll trap: {onward.Message}");
                    }
                    continue;
                }
            }
            // Guards survived the wave: the option list comes back; pay or retreat this time.
            if (attack && attackWave == 0 &&
                TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string againSurface) &&
                string.Equals(againSurface, "FighterEncounter", StringComparison.OrdinalIgnoreCase))
            {
                string next = tollOffered ? "P" : "R";
                if (postAnswer is not null && LatestFighterOdds(submittedAt) is { } left)
                {
                    postAnswer = RivalTolls.Answer(false, left.Ours, left.Theirs, tollOffered);
                    if (postAnswer == TollAnswer.Attack && postRoundsLeft-- > 0)
                    {
                        attackWave = RivalTolls.Wave(left.Ours, left.Theirs);
                    }
                    next = attackWave > 0 ? "A" : postAnswer == TollAnswer.Pay ? "P" : "R";
                }
                attack = attackWave > 0;
                MtcRpcActionResult fallback = await submitCommand(next, false)
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!fallback.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the fighter-encounter response: {fallback.Message}");
                }
                continue;
            }
            // An autopilot leg goes on after the toll and asks whether to stop here: yes, as plain movement does.
            if (KeyTiming.AsksToStopHere(prompt.Text) && KeyTiming.MayAnswer(prompt.Timestamp, stoppedAt))
            {
                stoppedAt = DateTimeOffset.UtcNow;
                MtcRpcActionResult stop = await submitCommand("Y", false).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!stop.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the stop-in-sector answer: {stop.Message}");
                }
                continue;
            }
            // The toll is confirmed with "Do you want to pay it?" (no "(Y/N)" suffix on this server).
            if ((prompt.Text.Contains("(Y/N)", StringComparison.OrdinalIgnoreCase) ||
                 prompt.Text.Contains("Do you want to pay it", StringComparison.OrdinalIgnoreCase)) &&
                confirmations < 2 && KeyTiming.MayAnswer(prompt.Timestamp, confirmedAt))
            {
                confirmations++;
                confirmedAt = DateTimeOffset.UtcNow;
                MtcRpcActionResult confirm = await submitCommand("Y", false)
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!confirm.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the fighter-encounter confirmation: {confirm.Message}");
                }
            }
        }

        throw new TimeoutException("MTC did not return to the Command prompt after answering the fighter encounter.");
    }

    /// <summary>The model's verdict on a trapped ship, or null when there is none to be had in two minutes.</summary>
    private async Task<TollVerdict?> AskTollJudgeAsync(TollQuestion question, CancellationToken cancellationToken)
    {
        if (_tollJudge is not { } judge)
        {
            return null;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            return await judge(question, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            TWXProxy.Core.GlobalModules.DebugLog($"[FighterEncounter] no verdict from the model ({exception.Message}); the fixed rule decides.\n");
            return null;
        }
    }

    /// <summary>Sends one key to the latest prompt after verifying it is the expected surface.</summary>
    private async Task AnswerLatestPromptAsync(
        string expectedSurface,
        string key,
        string description,
        CancellationToken cancellationToken,
        bool appendEnter)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MtcServerPrompt? latestPrompt = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        if (latestPrompt is null ||
            !TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latestPrompt.Text, out string surface) ||
            !string.Equals(surface, expectedSurface, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Did not {description}: the latest live prompt is not {expectedSurface}.");
        }

        TWXProxy.Core.GlobalModules.DebugLog($"[{expectedSurface}] {description}.\n");
        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult result = await submitCommand(key, appendEnter)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException($"MTC rejected the {description} input: {result.Message}");
        }

        // Return only after the server answers, so a duplicate request (the same prompt is often reported twice)
        // finds the new prompt and is refused instead of typing the key at the next prompt.
        DateTimeOffset deadline = submittedAt + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline &&
               !GetRecentPromptObservations().Any(prompt => prompt.Timestamp > submittedAt))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Answers N to "Do you really want to warp there? (Y/N)", which the server asks when a warp target has no known
    /// route. Declining keeps the ship where it is; left unanswered, the game drops the idle player to the TWGS menu.
    /// </summary>
    private async Task DeclineWarpConfirmationAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MtcServerPrompt? latestPrompt = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        if (latestPrompt is null ||
            !TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latestPrompt.Text, out string surface) ||
            !(string.Equals(surface, "WarpConfirmation", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(surface, "QuitConfirmation", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "The warp confirmation was not declined because the latest live prompt is not that question.");
        }

        TWXProxy.Core.GlobalModules.DebugLog("[WarpConfirmation] declining the warp.\n");
        MtcRpcActionResult result = await submitCommand("N", false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException($"MTC rejected declining the warp: {result.Message}");
        }
    }

    /// <summary>
    /// "How many holds of Equipment do you want to buy [" arrives before its default quantity when the server splits
    /// the line across packets; it is not an answerable prompt yet. Parsing it failed the trade and cost a recovery.
    /// </summary>
    private static bool IsPartialPortTradeQuantityPrompt(string text) =>
        text.TrimStart().StartsWith("How many holds of", StringComparison.OrdinalIgnoreCase) &&
        !text.Contains(']', StringComparison.Ordinal);

    /// <summary>A pause only accepts "continue", so Enter is safe there and nowhere else.</summary>
    private void EnsureLatestPromptIsPause()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MtcServerPrompt? latestPrompt = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        if (latestPrompt is null ||
            !TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latestPrompt.Text, out string surface) ||
            !string.Equals(surface, "Pause", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The pause was not continued because the latest live prompt is not a pause prompt.");
        }
    }

    private void EnsureCurrentAutopilotConfirmationPrompt()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MtcServerPrompt? latestPrompt = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        if (latestPrompt is null ||
            now - latestPrompt.Timestamp > MaximumPromptAge ||
            !TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latestPrompt.Text, out string surface) ||
            !string.Equals(surface, "AutopilotConfirmation", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Autopilot decline was not sent because the latest live prompt is not a fresh autopilot confirmation.");
        }
    }

    private IReadOnlyList<MtcServerPrompt> GetRecentPromptObservations()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return getRecentServerPrompts()
            .Select(prompt =>
            {
                DateTimeOffset? observedAt = prompt.IsPresenceHeartbeat
                    ? prompt.IsCurrentPromptConfirmed
                        ? prompt.Timestamp
                        : prompt.PromptObservedAt
                    : prompt.Timestamp;
                return observedAt is { } timestamp && timestamp <= now
                    ? prompt with { Timestamp = timestamp }
                    : null;
            })
            .OfType<MtcServerPrompt>()
            .ToArray();
    }

    private async Task WaitForAutopilotDeclineCompletionAsync(
        DateTimeOffset submittedAt,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        DateTimeOffset lastHandledPromptAt = submittedAt.AddTicks(-1);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MtcServerPrompt? prompt = GetRecentPromptObservations()
                .Where(candidate =>
                    candidate.Timestamp >= submittedAt &&
                    candidate.Timestamp > lastHandledPromptAt)
                .OrderBy(candidate => candidate.Timestamp)
                .FirstOrDefault();
            if (prompt is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            lastHandledPromptAt = prompt.Timestamp;
            if (TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string surface) &&
                string.Equals(surface, "Command", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out surface) &&
                string.Equals(surface, "AutopilotConfirmation", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            throw new InvalidOperationException(
                $"Autopilot decline did not return to Command; the latest prompt is '{surface}'.");
        }

        throw new TimeoutException(
            "MTC did not observe a fresh Command prompt after declining autopilot engagement.");
    }

    private async Task PreventMultiHopMovementAsync(
        DateTimeOffset submittedAt,
        CancellationToken cancellationToken,
        int targetSector,
        bool enterAvoided)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + MovementPromptObservationWindow;
        DateTimeOffset lastPromptAt = submittedAt.AddTicks(-1);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MtcServerPrompt? prompt = GetRecentPromptObservations()
                .Where(candidate =>
                    candidate.Timestamp >= submittedAt &&
                    candidate.Timestamp > lastPromptAt)
                .OrderBy(candidate => candidate.Timestamp)
                .FirstOrDefault();
            if (prompt is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            lastPromptAt = prompt.Timestamp;
            if (!TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(
                    prompt.Text,
                    out string promptSurface))
            {
                continue;
            }

            if (string.Equals(
                    promptSurface,
                    "AutopilotConfirmation",
                    StringComparison.OrdinalIgnoreCase))
            {
                await SubmitMovementPromptResponseAsync(
                    "N",
                    "decline multi-hop autopilot",
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(
                    promptSurface,
                    "StopInSector",
                    StringComparison.OrdinalIgnoreCase))
            {
                await SubmitMovementPromptResponseAsync(
                    "Y",
                    "stop at the current sector",
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            // A warp across an interdicted or hostile sector asks for confirmation: decline it here so the
            // move fails cleanly instead of stalling until the watchdog tries to decline a prompt that has moved on.
            if (string.Equals(promptSurface, "WarpConfirmation", StringComparison.OrdinalIgnoreCase))
            {
                // Travel's own choice, and only for the warning that names that sector.
                if (enterAvoided && await AcceptAvoidedWarpAsync(agentId, targetSector, cancellationToken).ConfigureAwait(false))
                {
                    enterAvoided = false;
                    continue;
                }
                await SubmitMovementPromptResponseAsync(
                    "N",
                    "decline the warp confirmation",
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(promptSurface, "MoveSector", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(promptSurface, "Command", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Guard fighters met on arrival: answer at once rather than leave the prompt for the stall watchdog.
            if (string.Equals(promptSurface, "FighterEncounter", StringComparison.OrdinalIgnoreCase))
            {
                await ResolveFighterEncounterAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            throw new InvalidOperationException(
                $"Movement stopped at an unexpected prompt: '{prompt.Text}'.");
        }

        throw new TimeoutException(
            "MTC did not observe a fresh movement result prompt after submitting the destination.");
    }

    private async Task SubmitMovementPromptResponseAsync(
        string response,
        string purpose,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                $"MTC could not {purpose} because game actions were disabled.");
        }

        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult result = await submitCommand(response, false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the response to {purpose}: {result.Message}");
        }

        await WaitForCommandAfterMovementResponseAsync(
            submittedAt,
            purpose,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task AbortActionForMovementPromptAsync(
        string action,
        string promptSurface,
        CancellationToken cancellationToken)
    {
        bool isAutopilotPrompt = string.Equals(
            promptSurface,
            "AutopilotConfirmation",
            StringComparison.OrdinalIgnoreCase);
        await SubmitMovementPromptResponseAsync(
            isAutopilotPrompt ? "N" : "Y",
            isAutopilotPrompt
                ? $"decline autopilot during {action}"
                : $"stop at the current sector during {action}",
            cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException(
            $"{action} was interrupted by a {promptSurface} prompt; the movement prompt was handled safely and the action must be verified before retrying.");
    }

    /// <summary>
    /// Runs the ship computer's course plotter (no turns are used). TWX records the printed path's warps, so the
    /// worker's shortest-path routing can then reach a sector the character has never charted a route to.
    /// </summary>
    private async Task PlotCourseToSectorAsync(int targetSector, CancellationToken cancellationToken)
    {
        if (!isAtCommandPrompt())
        {
            throw new InvalidOperationException("A course plot requires the TradeWars Command prompt.");
        }

        await SubmitCoursePlotInputAsync("C", appendEnter: false, "Computer command", cancellationToken)
            .ConfigureAwait(false);
        await SubmitCoursePlotInputAsync("F", appendEnter: false, "starting sector", cancellationToken)
            .ConfigureAwait(false);
        await SubmitCoursePlotInputAsync(string.Empty, appendEnter: true, "destination sector", cancellationToken)
            .ConfigureAwait(false);
        string response = await SubmitCoursePlotInputAsync(
                targetSector.ToString(CultureInfo.InvariantCulture),
                appendEnter: true,
                "Computer command",
                cancellationToken,
                "No route within")
            .ConfigureAwait(false);
        if (response.Contains("No route within", StringComparison.OrdinalIgnoreCase))
        {
            // Decline clearing the avoid list; the computer then returns to its own prompt.
            await SubmitCoursePlotInputAsync("N", appendEnter: false, "Computer command", cancellationToken)
                .ConfigureAwait(false);
        }

        TWXProxy.Core.GlobalModules.DebugLog($"[CoursePlot] target={targetSector} result={(response.Contains("No route", StringComparison.OrdinalIgnoreCase) ? "no route" : "plotted")}.\n");
        DateTimeOffset quitAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult quitResult = await submitCommand("Q", false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!quitResult.Success)
        {
            throw new InvalidOperationException($"MTC rejected leaving the ship computer: {quitResult.Message}");
        }

        await WaitForCommandAfterMovementResponseAsync(quitAt, "course plot", cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string> SubmitCoursePlotInputAsync(
        string input,
        bool appendEnter,
        string expectedText,
        CancellationToken cancellationToken,
        string? alternateText = null)
    {
        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult result = await submitCommand(input, appendEnter)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException($"MTC rejected a course-plot input: {result.Message}");
        }

        DateTimeOffset deadline = DateTimeOffset.UtcNow + MovementPromptCompletionTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerable<MtcServerPrompt> observed = GetRecentPromptObservations()
                .Concat(getRecentServerLines?.Invoke() ?? [])
                .Where(line => line.Timestamp >= submittedAt);
            foreach (MtcServerPrompt line in observed.OrderBy(line => line.Timestamp))
            {
                if (line.Text.Contains(expectedText, StringComparison.OrdinalIgnoreCase) ||
                    alternateText is not null &&
                    line.Text.Contains(alternateText, StringComparison.OrdinalIgnoreCase))
                {
                    return line.Text;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException($"MTC did not observe '{expectedText}' during the course plot.");
    }

    private async Task WaitForCommandAfterMovementResponseAsync(
        DateTimeOffset submittedAt,
        string purpose,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + MovementPromptCompletionTimeout;
        DateTimeOffset lastPromptAt = submittedAt.AddTicks(-1);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MtcServerPrompt? prompt = GetRecentPromptObservations()
                .Where(candidate =>
                    candidate.Timestamp >= submittedAt &&
                    candidate.Timestamp > lastPromptAt)
                .OrderBy(candidate => candidate.Timestamp)
                .FirstOrDefault();
            if (prompt is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            lastPromptAt = prompt.Timestamp;
            if (!TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(
                    prompt.Text,
                    out string promptSurface))
            {
                continue;
            }
            if (string.Equals(promptSurface, "Command", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (string.Equals(promptSurface, "AutopilotConfirmation", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(promptSurface, "StopInSector", StringComparison.OrdinalIgnoreCase) ||
                // The echo of the sub-menu's own prompt ("Computer command [TL=...]? Q") arrives before the Command
                // prompt it returns to (observed 2026-11-28 12:33, once the Computer menu stopped reading as Command).
                string.Equals(promptSurface, "Computer", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(promptSurface, "Corporate", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            throw new InvalidOperationException(
                $"MTC did not return to Command after {purpose}; the latest prompt is '{promptSurface}'.");
        }

        throw new TimeoutException(
            $"MTC did not observe a fresh Command prompt after {purpose} within {MovementPromptCompletionTimeout.TotalSeconds:N0} seconds.");
    }

    private async Task CompletePortTradeAsync(
        DateTimeOffset submittedAt,
        TradeProduct? requestedProduct,
        bool sellingExistingCargo,
        TradeProduct? followUpBuyProduct,
        long? availableCredits,
        CancellationToken cancellationToken,
        PortTradeQuoteSelection? recoveredQuoteSelection = null)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddMinutes(2);
        DateTimeOffset lastHandledPromptAt = submittedAt.AddTicks(-1);
        bool requestedTradeSelected = false;
        bool followUpTradeSelected = false;
        bool sawQuantityPrompt = recoveredQuoteSelection is not null;
        bool selectedTradeForQuote = recoveredQuoteSelection is not null;
        int portDataLineSkips = 0;
        bool selectedTradeIsSale = recoveredQuoteSelection?.SellingExistingCargo ?? false;
        TradeProduct? selectedTradeProduct = recoveredQuoteSelection?.Product;
        int? selectedQuantity = recoveredQuoteSelection?.Quantity;
        long? currentAvailableCredits = availableCredits;
        DateTimeOffset? commandPromptObservedAt = null;
        var handledQuantityPrompts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var answeredQuantityPrompts = new HashSet<(TradeProduct Product, bool IsSale, int Maximum, int Answer)>();
        var answeredOfferPrices = new HashSet<long>();
        bool counterOfferSent = false;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _commandsApproved) == 0)
            {
                throw new UnauthorizedAccessException(
                    "Port trade prompt handling stopped because MTC action approval was disabled.");
            }

            MtcServerPrompt[] pendingPrompts = GetRecentPromptObservations()
                .Where(candidate =>
                    !candidate.IsPresenceHeartbeat &&
                    candidate.Timestamp >= submittedAt &&
                    candidate.Timestamp > lastHandledPromptAt &&
                    !IsPartialPortTradeQuantityPrompt(candidate.Text) &&
                    // A status line caught unterminated is no prompt ("You have 1,007,194 credits", 2026-12-23 14:29).
                    !LLMSurvivingProxyAgent.Core.ServerDataLines.MistakenForPrompt(candidate.Text) &&
                    !IsAnsweredPortTradePromptEcho(
                        candidate.Text,
                        answeredQuantityPrompts,
                        answeredOfferPrices))
                .OrderBy(candidate => candidate.Timestamp)
                .ToArray();
            if (LLMSurvivingProxyAgent.Core.ServerDataLines.OnlyCommandAgain([.. pendingPrompts.Select(candidate => candidate.Text)]))
            {
                pendingPrompts = [pendingPrompts[^1]];
            }
            if (pendingPrompts.Length > 1)
            {
                throw new InvalidDataException(
                    $"MTC observed multiple new port-trade prompts before replying to '{pendingPrompts[0].Text}'. No response was sent because that prompt may no longer be active.");
            }

            MtcServerPrompt? prompt = pendingPrompts.FirstOrDefault();
            if (prompt is null)
            {
                if (commandPromptObservedAt is { } commandPromptAt &&
                    DateTimeOffset.UtcNow - commandPromptAt >= PortTradeCommandQuietPeriod)
                {
                    // Without a quantity prompt the port had nothing to trade ("You don't have anything they want");
                    // the server is back at Command, so the trade is over instead of waiting out the 2-minute timeout.
                    if (!sawQuantityPrompt)
                    {
                        TWXProxy.Core.GlobalModules.DebugLog("[PortTrade] Port offered no trade; back at Command.\n");
                    }
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            lastHandledPromptAt = prompt.Timestamp;
            if (TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string movementSurface) &&
                (string.Equals(movementSurface, "AutopilotConfirmation", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(movementSurface, "StopInSector", StringComparison.OrdinalIgnoreCase)))
            {
                await AbortActionForMovementPromptAsync(
                    "port trade",
                    movementSurface,
                    cancellationToken).ConfigureAwait(false);
            }

            if (TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string surface) &&
                string.Equals(surface, "Command", StringComparison.OrdinalIgnoreCase))
            {
                // Before any quantity prompt, only a blank Command prompt counts: the echo of the docking key
                // ("Command ... ? : P") is not the end of the trade.
                if (commandPromptObservedAt is null &&
                    (sawQuantityPrompt || prompt.Text.TrimEnd().EndsWith(':')))
                {
                    commandPromptObservedAt = prompt.Timestamp;
                }

                continue;
            }

            if (TryParsePortTradeQuantityPrompt(
                prompt.Text,
                out TradeProduct offeredProduct,
                out bool offeredAsSale,
                out int maximumQuantity))
            {
                if (!handledQuantityPrompts.Add(prompt.Text))
                {
                    continue;
                }

                commandPromptObservedAt = null;
                sawQuantityPrompt = true;
                counterOfferSent = false;
                int quantity = 0;
                // Recovered trades start at the quantity prompt, after the balance line was printed, so look back briefly.
                int? emptyHolds = offeredAsSale
                    ? null
                    : GetLatestEmptyHolds(
                        submittedAt < prompt.Timestamp.AddSeconds(-30) ? submittedAt : prompt.Timestamp.AddSeconds(-30),
                        prompt.Timestamp);
                selectedTradeForQuote = false;
                selectedTradeProduct = null;
                selectedQuantity = 0;
                if (!requestedTradeSelected &&
                    requestedProduct is { } product &&
                    offeredProduct == product &&
                    offeredAsSale == sellingExistingCargo)
                {
                    requestedTradeSelected = true;
                    quantity = GetAutonomousPortTradeQuantity(maximumQuantity, offeredAsSale, emptyHolds);
                    selectedTradeForQuote = quantity > 0;
                    selectedTradeIsSale = offeredAsSale;
                    selectedTradeProduct = offeredProduct;
                    selectedQuantity = quantity;
                }
                // A missing sale prompt in telemetry must not discard the planned follow-up buy.
                else if (!followUpTradeSelected &&
                         followUpBuyProduct is { } nextProduct &&
                         offeredProduct == nextProduct &&
                         !offeredAsSale)
                {
                    followUpTradeSelected = true;
                    quantity = GetAutonomousPortTradeQuantity(maximumQuantity, offeredAsSale, emptyHolds);
                    selectedTradeForQuote = quantity > 0;
                    selectedTradeIsSale = false;
                    selectedTradeProduct = offeredProduct;
                    selectedQuantity = quantity;
                }

                TWXProxy.Core.GlobalModules.DebugLog(
                    $"[PortTrade] Quantity prompt product={offeredProduct} sale={offeredAsSale} maximum={maximumQuantity} emptyHolds={emptyHolds?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} selected={quantity} selectedProduct={selectedTradeProduct?.ToString() ?? "none"} credits={currentAvailableCredits?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.\n");
                answeredQuantityPrompts.Add((
                    offeredProduct,
                    offeredAsSale,
                    maximumQuantity,
                    quantity));
                await SubmitPortTradeInputAsync(
                    quantity.ToString(CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (prompt.Text.StartsWith("Your offer", StringComparison.OrdinalIgnoreCase))
            {
                commandPromptObservedAt = null;
                if (isNativeHaggleEnabled())
                {
                    throw new InvalidOperationException(
                        "Native haggling became enabled during a port trade; the quote was left unanswered to prevent an unintended offer.");
                }

                Match offerMatch = PortTradeOfferPrompt.Match(prompt.Text);
                if (!offerMatch.Success ||
                    !long.TryParse(
                        offerMatch.Groups["price"].Value,
                        NumberStyles.AllowThousands,
                        CultureInfo.InvariantCulture,
                        out long quotedPrice) ||
                    quotedPrice <= 0)
                {
                    throw new InvalidDataException(
                        $"MTC could not safely accept the port quote: '{prompt.Text}'. No response was sent.");
                }

                if (!selectedTradeForQuote)
                {
                    throw new InvalidDataException(
                        "MTC could not correlate the port quote to a selected product and quantity; no response was sent.");
                }

                bool quoteAffordable = selectedTradeIsSale ||
                    currentAvailableCredits is { } credits && quotedPrice <= credits;
                string quoteReason = selectedTradeIsSale
                        ? "selected sale"
                        : currentAvailableCredits is not { } available
                            ? "verified credit balance unavailable"
                            : quotedPrice > available
                                ? "quote exceeds verified credits"
                                : "quote is affordable";
                TWXProxy.Core.GlobalModules.DebugLog(
                    $"[PortTrade] Quote product={selectedTradeProduct?.ToString() ?? "none"} quantity={selectedQuantity?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} amount={quotedPrice} credits={currentAvailableCredits?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} sale={selectedTradeIsSale} accept={quoteAffordable} reason={quoteReason}.\n");
                // A quote slightly above the balance is usually haggled down: counter once with every verified credit
                // instead of cancelling with 0. A second unaffordable quote in the same dialog is declined.
                if (!quoteAffordable &&
                    !counterOfferSent &&
                    currentAvailableCredits is { } counterCredits &&
                    counterCredits > 0 &&
                    counterCredits * 100 >= quotedPrice * MinimumCounterOfferPercent)
                {
                    counterOfferSent = true;
                    TWXProxy.Core.GlobalModules.DebugLog(
                        $"[PortTrade] Counter-offer product={selectedTradeProduct?.ToString() ?? "none"} quote={quotedPrice} offer={counterCredits}.\n");
                    answeredOfferPrices.Add(counterCredits);
                    await SubmitPortTradeInputAsync(
                            counterCredits.ToString(CultureInfo.InvariantCulture),
                            cancellationToken)
                        .ConfigureAwait(false);
                    currentAvailableCredits = 0;
                    continue;
                }

                if (!quoteAffordable)
                {
                    answeredOfferPrices.Add(0);
                    await SubmitPortTradeInputAsync("0", cancellationToken).ConfigureAwait(false);
                    selectedTradeForQuote = false;
                    selectedTradeProduct = null;
                    selectedQuantity = null;
                    continue;
                }

                answeredOfferPrices.Add(quotedPrice);
                await SubmitPortTradeInputAsync(
                        quotedPrice.ToString(CultureInfo.InvariantCulture),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (selectedTradeIsSale)
                {
                    currentAvailableCredits = currentAvailableCredits is { } saleCredits
                        ? checked(saleCredits + quotedPrice)
                        : quotedPrice;
                }
                else if (currentAvailableCredits is { } purchaseCredits)
                {
                    currentAvailableCredits = purchaseCredits - quotedPrice;
                }

                selectedTradeForQuote = false;
                selectedTradeProduct = null;
                selectedQuantity = null;
                continue;
            }

            if (IsPartialPortTradeQuantityPrompt(prompt.Text))
            {
                // The rest of the prompt (default quantity) is still arriving; wait for the complete line.
                continue;
            }

            if (portDataLineSkips < 50 && LLMSurvivingProxyAgent.Core.ServerDataLines.MistakenForPrompt(prompt.Text))
            {
                // A report line caught unterminated (the "Items  Status  Trading % of max OnBoard" header, corp-a 2026-12-23 03:34).
                portDataLineSkips++;
                continue;
            }

            if (prompt.Text.StartsWith("How many holds of", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"MTC could not safely parse the port quantity prompt: '{prompt.Text}'. No response was sent.");
            }

            throw new InvalidOperationException(
                $"Port trade stopped at an unexpected prompt: '{prompt.Text}'. No response was sent.");
        }

        throw new TimeoutException(
            "MTC did not observe the TradeWars Command prompt after the port trade transaction.");
    }

    private static bool IsAnsweredPortTradePromptEcho(
        string prompt,
        HashSet<(TradeProduct Product, bool IsSale, int Maximum, int Answer)> answeredQuantityPrompts,
        HashSet<long> answeredOfferPrices)
    {
        Match quantityMatch = PortTradeQuantityPrompt.Match(prompt);
        if (quantityMatch.Success &&
            TryParsePortTradeQuantityPrompt(
                prompt,
                out TradeProduct product,
                out bool isSale,
                out int maximum))
        {
            string answerText = prompt[quantityMatch.Length..].Trim().Replace(",", string.Empty, StringComparison.Ordinal);
            // Also caught part-typed ("... sell [180]? 18" for 180, corp-a's member 03, 2026-12-23 17:07).
            if (answerText.Length > 0 && answerText.All(char.IsAsciiDigit) &&
                answeredQuantityPrompts.Any(answered =>
                    answered.Product == product && answered.IsSale == isSale && answered.Maximum == maximum &&
                    answered.Answer.ToString(CultureInfo.InvariantCulture).StartsWith(answerText, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        Match offerMatch = PortTradeOfferPrompt.Match(prompt);
        if (!offerMatch.Success)
        {
            return false;
        }

        string submittedOfferText = prompt[offerMatch.Length..].Trim().Replace(",", string.Empty, StringComparison.Ordinal);
        // The echo can be caught part-typed ("Your offer [927] ? 9" for an answer of 927, corp-a's member 03, 2026-12-23 14:28):
        // the start of an answer sent is its echo too.
        return submittedOfferText.Length > 0 && submittedOfferText.All(char.IsAsciiDigit) &&
               answeredOfferPrices.Any(price => price.ToString(CultureInfo.InvariantCulture)
                   .StartsWith(submittedOfferText, StringComparison.Ordinal));
    }

    private sealed record PortTradeQuoteSelection(
        TradeProduct Product,
        bool SellingExistingCargo,
        int? Quantity);

    private async Task SubmitPortTradeInputAsync(
        string input,
        CancellationToken cancellationToken)
    {
        MtcRpcActionResult result = await submitCommand(input, true)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected a bounded port-trade response: {result.Message}");
        }
    }

    private const int MinimumCounterOfferPercent = 90;

    internal static int GetAutonomousPortTradeQuantity(int maximumQuantity)
    {
        if (maximumQuantity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumQuantity));
        }

        return maximumQuantity;
    }

    /// <summary>
    /// For purchases limited by credits or port stock (the server's default is below the empty holds), buy ~8% fewer
    /// units: the default is computed at the port's listed price, and the negotiated quote is often slightly higher,
    /// which made the full default unaffordable and the purchase was declined.
    /// </summary>
    internal static int GetAutonomousPortTradeQuantity(int maximumQuantity, bool isSale, int? emptyHolds)
    {
        int quantity = GetAutonomousPortTradeQuantity(maximumQuantity);
        if (isSale || quantity <= 1 || emptyHolds is not { } holds || quantity >= holds)
        {
            return quantity;
        }

        int margin = Math.Max(1, (int)Math.Ceiling(quantity * 0.08));
        return Math.Max(1, quantity - margin);
    }

    private static readonly Regex PortTradeBalanceLine = new(
        @"You have\s+(?<credits>[\d,]+)\s+credits and\s+(?<holds>[\d,]+)\s+empty cargo holds",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private int? GetLatestEmptyHolds(DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        IReadOnlyList<MtcServerPrompt> lines = getRecentServerLines?.Invoke() ?? [];
        for (int index = lines.Count - 1; index >= 0; index--)
        {
            MtcServerPrompt line = lines[index];
            if (line.Timestamp < notBefore || line.Timestamp > notAfter)
            {
                continue;
            }

            Match match = PortTradeBalanceLine.Match(line.Text);
            if (match.Success &&
                int.TryParse(match.Groups["holds"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out int holds))
            {
                return holds;
            }
        }

        return null;
    }

    private IReadOnlySet<int> _bustedPorts = new HashSet<int>();

    public Task MarkBustedPortsAsync(string agentId, IReadOnlyCollection<int> ports, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        _bustedPorts = ports.ToHashSet();
        if (TWXProxy.Core.ScriptRef.GetActiveDatabase() is { SectorCount: < int.MaxValue } database)
        {
            BustedPortMarks.Sync(database.SectorCount, sector => database.GetSectorVar(sector, BustedPortMarks.Parameter),
                (sector, mark) => database.SetSectorVar(sector, BustedPortMarks.Parameter, mark), ports.ToHashSet());
        }
        return Task.CompletedTask;
    }

    private IReadOnlySet<int> _truceCorps = new HashSet<int>();
    private bool _trucesTold;
    private Func<TollQuestion, CancellationToken, Task<TollVerdict?>>? _tollJudge;
    private DateTimeOffset _tollWaitUntil;

    public Task SetTollJudgeAsync(string agentId, Func<TollQuestion, CancellationToken, Task<TollVerdict?>> judge)
    {
        ValidateAgentId(agentId);
        _tollJudge = judge;
        return Task.CompletedTask;
    }

    public Task SetTruceCorpsAsync(string agentId, IReadOnlyCollection<int> corps, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        _truceCorps = corps.ToHashSet();
        _trucesTold = true;
        if (TWXProxy.Core.ScriptRef.GetActiveDatabase() is { } database)
        {
            database.SetSectorVar(1, RivalTolls.Parameter, RivalTolls.Mark(corps));
        }
        return Task.CompletedTask;
    }

    public async Task StartWorldTradeModeAsync(
        string currentAgentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "TWX World Trade mode is disabled until MTC action approval is enabled.");
        }

        // The World Trade script haggles on its own. With native haggling also on, both answered the same quote and
        // the leftover bid reached the Command prompt, where the game took it as a sector number and offered a
        // move/TransWarp there (user report and log, 2026-11-25). Only one haggler may run: suspend the native one
        // for the script's lifetime (restored by StopWorldTradeModeAsync).
        if (isNativeHaggleEnabled() && setNativeHaggleEnabled is not null)
        {
            setNativeHaggleEnabled(false);
            Volatile.Write(ref _nativeHaggleSuspendedForWorldTrade, 1);
            TWXProxy.Core.GlobalModules.DebugLog("[WorldTrade] Native haggle suspended while the World Trade script runs.\n");
        }

        MtcRpcActionResult result = await runWorldTradeScript(WorldTradeScriptReference)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            RestoreNativeHaggleAfterWorldTrade();
            throw new InvalidOperationException(
                $"MTC rejected TWX World Trade mode: {result.Message}");
        }
    }

    private int _nativeHaggleSuspendedForWorldTrade;
    private int _nativeHaggleSuspendedForScript;

    /// <summary>
    /// Scripts that haggle at ports themselves (Mass Upgrade, the port fuel gather) run with the native haggler off, as World
    /// Trade does: both answered one price prompt ("5428" and "5901") and Mass Upgrade then sat silent, corp-a's CEO,
    /// 2026-12-23 17:32.
    /// </summary>
    private void SuspendNativeHaggleForScript(string scriptName)
    {
        if (isNativeHaggleEnabled() && setNativeHaggleEnabled is not null)
        {
            setNativeHaggleEnabled(false);
            Volatile.Write(ref _nativeHaggleSuspendedForScript, 1);
            TWXProxy.Core.GlobalModules.DebugLog($"[Script] Native haggle suspended while {scriptName} runs.\n");
        }
    }

    private void RestoreNativeHaggleAfterScript()
    {
        if (Interlocked.Exchange(ref _nativeHaggleSuspendedForScript, 0) == 1 &&
            setNativeHaggleEnabled is not null &&
            !isNativeHaggleEnabled())
        {
            setNativeHaggleEnabled(true);
            TWXProxy.Core.GlobalModules.DebugLog("[Script] Native haggle restored after the script.\n");
        }
    }

    private void RestoreNativeHaggleAfterWorldTrade()
    {
        if (Interlocked.Exchange(ref _nativeHaggleSuspendedForWorldTrade, 0) == 1 &&
            setNativeHaggleEnabled is not null &&
            !isNativeHaggleEnabled())
        {
            setNativeHaggleEnabled(true);
            TWXProxy.Core.GlobalModules.DebugLog("[WorldTrade] Native haggle restored after World Trade.\n");
        }
    }

    public async Task StopWorldTradeModeAsync(
        string currentAgentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "Stopping TWX World Trade mode is disabled until MTC action approval is enabled.");
        }
        // Normally only at Command. A script hung at its own question (observed: the autopilot confirmation, left
        // unanswered until the server's idle kick, every five minutes) may be stopped once that prompt has sat for a
        // minute; the watchdog then answers the prompt itself.
        // Presence heartbeats re-observe the same prompt every few seconds; only a real prompt counts.
        MtcServerPrompt? latestPrompt = GetRecentPromptObservations()
            .Where(prompt => !prompt.IsPresenceHeartbeat)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        bool hungAtPrompt = latestPrompt is not null &&
                            DateTimeOffset.UtcNow - latestPrompt.Timestamp >= TimeSpan.FromSeconds(60);
        if (!isAtCommandPrompt() && !hungAtPrompt)
        {
            throw new InvalidOperationException(
                "TWX World Trade mode may only be stopped at a verified TradeWars Command prompt.");
        }
        if (stopScriptByName is null)
        {
            throw new InvalidOperationException(
                "MTC is not configured to stop the fixed World Trade script by name.");
        }
        if (!await isWorldTradeModeRunning().WaitAsync(cancellationToken).ConfigureAwait(false))
        {
            RestoreNativeHaggleAfterWorldTrade();
            throw new InvalidOperationException(
                "TWX World Trade is not running; no stop request was sent.");
        }

        MtcRpcActionResult result = await stopScriptByName(WorldTradeScriptReference)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the fixed World Trade stop request: {result.Message}");
        }
        DateTimeOffset stopDeadline = DateTimeOffset.UtcNow + StarDockPromptTimeout;
        while (DateTimeOffset.UtcNow < stopDeadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await isWorldTradeModeRunning().WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                RestoreNativeHaggleAfterWorldTrade();
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken)
                .ConfigureAwait(false);
        }

        throw new TimeoutException(
            "MTC accepted the World Trade stop request, but the fixed script is still reported as running.");
    }

    public async Task StartStarDockShopperAsync(
        string currentAgentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "TWX Dock Shopper is disabled until MTC action approval is enabled.");
        }
        if (!isAtCommandPrompt())
        {
            throw new InvalidOperationException(
                "TWX Dock Shopper requires the TradeWars Command prompt.");
        }

        if (runDockShopperScript is null)
        {
            throw new InvalidOperationException(
                "MTC is not configured to launch the allowlisted Dock Shopper script.");
        }

        MtcRpcActionResult result = await runDockShopperScript(DockShopperScriptReference)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the allowlisted Dock Shopper script: {result.Message}");
        }
    }

    public async Task<bool> IsStarDockShopperRunningAsync(
        string currentAgentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        if (isDockShopperRunning is null)
        {
            throw new InvalidOperationException(
                "MTC does not provide active-script status for the Dock Shopper.");
        }

        return await isDockShopperRunning()
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SendStarDockShopperInputAsync(
        string currentAgentId,
        char input,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "TWX Dock Shopper input is disabled until MTC action approval is enabled.");
        }
        if (input is not ('R' or 'Y' or 'X' or 'D'))
        {
            throw new ArgumentOutOfRangeException(
                nameof(input),
                "Only the allowlisted Dock Shopper keys R, Y, X, and D may be sent.");
        }
        if (!await IsStarDockShopperRunningAsync(currentAgentId, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "The Dock Shopper is not running; no menu input was sent.");
        }
        GameScriptInputPrompt? prompt = getCurrentScriptInputPrompt?.Invoke();
        if (prompt is null ||
            !prompt.SingleKey ||
            !Path.GetFileName(prompt.ScriptName).Equals(
                "ls-dock-shopper-v33.ts",
                StringComparison.OrdinalIgnoreCase) ||
            !ScriptInputPromptPolicy.IsSafeResponse(prompt, input.ToString()))
        {
            throw new InvalidOperationException(
                "The Dock Shopper has no current prompt that permits this input.");
        }
        if (submitScriptInput is null)
        {
            throw new InvalidOperationException(
                "MTC is not configured to deliver input directly to the waiting Dock Shopper script.");
        }

        MtcRpcActionResult result = await submitScriptInput(prompt, input.ToString())
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the single-key Dock Shopper input '{input}': {result.Message}");
        }
    }

    public async Task<bool> IsApprovedScriptRunningAsync(
        string currentAgentId,
        string scriptName,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        string fileName = Path.GetFileName(scriptName);
        if (fileName.Equals("ls-dock-shopper-v33.ts", StringComparison.OrdinalIgnoreCase))
        {
            return await IsStarDockShopperRunningAsync(currentAgentId, cancellationToken)
                .ConfigureAwait(false);
        }
        if (fileName.Equals("2-worldtrade.ts", StringComparison.OrdinalIgnoreCase))
        {
            return await IsWorldTradeModeRunningAsync(currentAgentId, cancellationToken)
                .ConfigureAwait(false);
        }

        return false;
    }

    public async Task SendScriptInputResponseAsync(
        string currentAgentId,
        GameScriptInputPrompt prompt,
        string response,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "Script prompt responses are disabled until MTC action approval is enabled.");
        }
        if (!ScriptInputPromptPolicy.IsSafeResponse(prompt, response))
        {
            throw new ArgumentException(
                "The script prompt response is not permitted by the observed prompt.",
                nameof(response));
        }
        GameScriptInputPrompt? currentPrompt = getCurrentScriptInputPrompt?.Invoke();
        if (currentPrompt is null ||
            currentPrompt.ObservedAt != prompt.ObservedAt ||
            currentPrompt.SingleKey != prompt.SingleKey ||
            !string.Equals(currentPrompt.ScriptName, prompt.ScriptName, StringComparison.Ordinal) ||
            !string.Equals(currentPrompt.Text, prompt.Text, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The script input prompt changed before the response could be sent.");
        }
        if (!await IsApprovedScriptRunningAsync(
                currentAgentId,
                prompt.ScriptName,
                cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "The prompt's approved script is not running; no response was sent.");
        }

        if (submitScriptInput is null)
        {
            throw new InvalidOperationException(
                "MTC is not configured to deliver input directly to the waiting approved script.");
        }

        MtcRpcActionResult result = await submitScriptInput(prompt, response)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the script prompt response: {result.Message}");
        }
    }

    public async Task<AutonomousRefurbQuote> OpenRefurbMenuAsync(
        string currentAgentId,
        int currentSector,
        int portClass,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureRefurbActionApproved(portClass);
        if (currentSector <= 0 || !isAtCommandPrompt())
        {
            throw new InvalidOperationException(
                "The Refurb menu can only be opened from a verified Command prompt and known sector.");
        }
        if (getRecentServerLines is null)
        {
            throw new InvalidOperationException(
                "MTC does not provide recent server text required to verify Refurb quote rows.");
        }

        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;
        await SubmitRefurbInputAsync(
            // Class 0: Port, Trade. The item prompt follows directly; an extra "y" only redisplayed the menu.
            portClass == 0 ? "pt" : "ps  gygqs  p",
            cancellationToken).ConfigureAwait(false);
        DateTimeOffset deadline = submittedAt + RefurbQuoteTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryParseRefurbQuote(
                    getRecentServerLines(),
                    submittedAt,
                    currentSector,
                    portClass,
                    out AutonomousRefurbQuote? quote))
            {
                return quote!;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken)
                .ConfigureAwait(false);
        }

        throw new TimeoutException(
            "MTC did not observe all three fresh Refurb quote rows after opening the verified port menu.");
    }

    public async Task ExecuteRefurbUpgradeAsync(
        string currentAgentId,
        AutonomousRefurbUpgrade upgrade,
        AutonomousRefurbQuote quote,
        long synchronizedCredits,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        ArgumentNullException.ThrowIfNull(quote);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureRefurbActionApproved(quote.PortClass);
        if (!Enum.IsDefined(upgrade))
        {
            throw new ArgumentOutOfRangeException(nameof(upgrade));
        }
        if (getRecentServerLines is null ||
            quote.ObservedAt > DateTimeOffset.UtcNow ||
            DateTimeOffset.UtcNow - quote.ObservedAt > RefurbQuoteTimeout ||
            !TryParseRefurbQuote(
                getRecentServerLines(),
                // ObservedAt is the newest quote row; the menu can redisplay, so earlier rows of the same
                // quote arrive slightly before it. The values must still match the quote exactly.
                quote.ObservedAt - RefurbQuoteRowSpread,
                quote.Sector,
                quote.PortClass,
                out AutonomousRefurbQuote? currentQuote) ||
            currentQuote is null ||
            currentQuote.CargoHoldUnitCost != quote.CargoHoldUnitCost ||
            currentQuote.CargoHoldsAvailable != quote.CargoHoldsAvailable ||
            currentQuote.FighterUnitCost != quote.FighterUnitCost ||
            currentQuote.FightersAvailable != quote.FightersAvailable ||
            currentQuote.ShieldUnitCost != quote.ShieldUnitCost ||
            currentQuote.ShieldsAvailable != quote.ShieldsAvailable)
        {
            throw new InvalidOperationException(
                "The Refurb quote is no longer fresh; inspect the menu again before purchasing.");
        }

        int quantity = AutonomousRefurbPurchasePolicy.GetMaximumPlannedQuantity(
            quote,
            upgrade,
            synchronizedCredits);
        if (quantity <= 0)
        {
            throw new InvalidOperationException(
                $"The verified credit reserve and live quote do not permit a {upgrade} purchase.");
        }

        // The terminal input path sends bytes verbatim; '*' is only Enter inside TWX scripts, so use a real CR.
        string input = upgrade switch
        {
            AutonomousRefurbUpgrade.CargoHolds => $"A{quantity}\rY",
            AutonomousRefurbUpgrade.Fighters => $"B{quantity}\r",
            AutonomousRefurbUpgrade.Shields => $"C{quantity}\r",
            _ => throw new ArgumentOutOfRangeException(nameof(upgrade))
        };
        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;
        await SubmitRefurbInputAsync(input, cancellationToken).ConfigureAwait(false);
        await WaitForServerLineAfterAsync(submittedAt, cancellationToken).ConfigureAwait(false);
        await CloseRefurbMenuAsync(currentAgentId, quote.PortClass, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task CloseRefurbMenuAsync(
        string currentAgentId,
        int portClass,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureRefurbActionApproved(portClass);
        if (isAtCommandPrompt())
        {
            return;
        }

        // A leading Enter backs out of a pending quantity prompt (blank = the default 0), where a bare 'Q' is
        // silently ignored and leaves the game parked; at the item menu it just redisplays the prompt.
        await SubmitRefurbInputAsync(
            portClass == 0 ? "\rQ" : "\rQQQ",
            cancellationToken).ConfigureAwait(false);
        DateTimeOffset deadline = DateTimeOffset.UtcNow + StarDockPromptTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (isAtCommandPrompt())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken)
                .ConfigureAwait(false);
        }

        throw new TimeoutException(
            "MTC did not observe the TradeWars Command prompt after closing the Refurb menu.");
    }

    public async Task StartMassColoniseAsync(string currentAgentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        EnsureAtCommandPromptFor("Mass Colonise");
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException("Mass Colonise is disabled until MTC action approval is enabled.");
        }
        await SilenceForScriptAsync(currentAgentId, "Mass Colonise", cancellationToken).ConfigureAwait(false);
        EnsureAtCommandPromptFor("Mass Colonise");
        MtcRpcActionResult result = await runWorldTradeScript("planet-citadel/2-masscolonise--twx30-scripts-pack2.ts")
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException($"MTC rejected Mass Colonise: {result.Message}");
        }
    }

    public async Task StartMassUpgradeAsync(string currentAgentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        EnsureAtCommandPromptFor("Mass Upgrade");
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException("Mass Upgrade is disabled until MTC action approval is enabled.");
        }
        await SilenceForScriptAsync(currentAgentId, "Mass Upgrade", cancellationToken).ConfigureAwait(false);
        EnsureAtCommandPromptFor("Mass Upgrade");
        // The script halts unless the cursor line is the Command prompt, and it was refused as "did not remain active" at
        // 09:50 and 12:32 on 2026-12-18 (once in five hours it ran): a bare Enter redraws that line first.
        await submitCommand(string.Empty, false).WaitAsync(cancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromMilliseconds(600), cancellationToken).ConfigureAwait(false);
        SuspendNativeHaggleForScript("Mass Upgrade");
        MtcRpcActionResult result;
        try
        {
            result = await runWorldTradeScript(IAutonomousGameScriptRunner.MassUpgradeScriptReference)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            RestoreNativeHaggleAfterScript();
            throw;
        }
        if (!result.Success)
        {
            RestoreNativeHaggleAfterScript();
            throw new InvalidOperationException($"MTC rejected Mass Upgrade: {result.Message}");
        }
    }

    private const string PortFuelGatherReference = "trading-cashing/port-fuel-to-planet-agent.ts";

    public async Task<bool> GatherPortFuelOreToPlanetAsync(
        string currentAgentId, int sector, int planetNumber, int quantity, int holds, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        // The script sits at the planet prompt, where Gather's own ship query ("/") never answers: 01 stood there 20+ minutes
        // (2026-12-08 18:44). The holds are passed in, so that query is never made.
        if (isScriptRunning is null || quantity < 1 || holds < 1 || Volatile.Read(ref _commandsApproved) == 0)
        {
            return false;
        }
        EnsureAtCommandPromptFor("Gather Fuel Ore");
        await SilenceForScriptAsync(currentAgentId, "the port fuel gather", cancellationToken).ConfigureAwait(false);
        EnsureAtCommandPromptFor("Gather Fuel Ore");
        string directory = System.IO.Path.Combine(TWXProxy.Core.SharedPathSettingsStore.Load().ScriptsDirectory, "trading-cashing");
        System.IO.Directory.CreateDirectory(directory);
        string[] scriptLines =
        [
            "setVar $Header~Script \"Port fuel to planet (agent)\"",
            "cutText CURRENTLINE $location 1 12",
            "if ($location <> \"Command [TL=\")",
            "  clientMessage \"This script must be run from the command menu\"",
            "  halt",
            "end",
            "reqRecording",
            "logging off",
            "gosub :Header~Pack2Header",
            $"setVar $Gather~Sector {sector}",
            "setVar $Gather~Product 1",
            "setVar $Gather~StayOnPlanet 0",
            $"setVar $Gather~IgnoreList {planetNumber}",
            $"setVar $Gather~PlanetID {planetNumber}",
            $"setVar $Gather~Quantity {quantity}",
            "setVar $Haggle~HaggleFactor 0",
            "setVar $Gather~Seek 0",
            $"setVar $Gather~Holds {holds}",
            "setVar $Move~Attack 3", // toll fighters are answered by tolls.ts
            "gosub :Gather~Gather",
            "halt",
            "",
            "include \"..\\includes\\aliases\\pink-scripts-scripts3-include\\header.ts\"",
            // Before gather.ts, which brings the scripts2 copies: the first file of a name is the one in use, and only ours have our fixes.
            "include \"..\\includes\\aliases\\pink-scripts-scripts3-include\\move.ts\"",
            "include \"..\\includes\\aliases\\pink-scripts-scripts3-include\\findProduct.ts\"",
            "include \"..\\includes\\aliases\\pink-scripts-scripts3-include\\moveProduct.ts\"",
            "include \"..\\includes\\aliases\\pink-scripts-scripts3-include\\gather.ts\"",
        ];
        string script = string.Join("\r\n", scriptLines) + "\r\n";
        await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(directory, "port-fuel-to-planet-agent.ts"), script, cancellationToken)
            .ConfigureAwait(false);
        SuspendNativeHaggleForScript("the port fuel gather");
        try
        {
            MtcRpcActionResult result = await runWorldTradeScript(PortFuelGatherReference).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!result.Success)
            {
                return false;
            }
            // The script drives the ship; wait for it to finish (each load is one trip, so a long stock takes minutes).
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddMinutes(25);
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            while (DateTimeOffset.UtcNow < deadline && await isScriptRunning("port-fuel-to-planet").WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            if (stopScriptByName is not null && await isScriptRunning("port-fuel-to-planet").WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                // Never leave a stalled script holding the session.
                await stopScriptByName("port-fuel-to-planet-agent.ts").WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            RestoreNativeHaggleAfterScript();
            // This call outlasts the lines the worker can still read, so it ends its own silence.
            await EndScriptSilenceAsync(currentAgentId, "the port fuel gather").ConfigureAwait(false);
        }
    }

    private static string SellStealMovePath(string agentId, bool results) => results
        ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sell-steal-move-{agentId}.txt")
        : System.IO.Path.Combine(TWXProxy.Core.SharedPathSettingsStore.Load().ScriptsDirectory, "trading-cashing", SellStealMoveScript.FileName(agentId));

    public async Task StartSellStealMoveAsync(
        string currentAgentId, int first, int second, int holds, int steals, CancellationToken cancellationToken = default,
        int viaFirst = 0, int viaSecond = 0)
    {
        ValidateAgentId(currentAgentId);
        EnsureAtCommandPromptFor("Sell-steal-move");
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException("Sell-steal-move is disabled until MTC action approval is enabled.");
        }
        string results = SellStealMovePath(currentAgentId, results: true);
        string script = SellStealMovePath(currentAgentId, results: false);
        System.IO.File.Delete(results);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(script)!);
        await System.IO.File.WriteAllTextAsync(script, SellStealMoveScript.Build(first, second, holds, steals, results, RivalTolls.Mark(_truceCorps), viaFirst: viaFirst, viaSecond: viaSecond), cancellationToken).ConfigureAwait(false);
        await SilenceForScriptAsync(currentAgentId, "Sell-steal-move", cancellationToken).ConfigureAwait(false);
        EnsureAtCommandPromptFor("Sell-steal-move");
        // As for Mass Upgrade: the script halts unless the cursor line is the Command prompt, and it answers the port itself.
        await submitCommand(string.Empty, false).WaitAsync(cancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromMilliseconds(600), cancellationToken).ConfigureAwait(false);
        SuspendNativeHaggleForScript("Sell-steal-move");
        MtcRpcActionResult started;
        try
        {
            // By its full path: the engine looks for a relative one from the folder of the last script it ran, so each second run was looked for
            // under trading-cashing/trading-cashing (both corps, 2026-12-28 15:58 and 16:26).
            started = await runWorldTradeScript(script).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            RestoreNativeHaggleAfterScript();
            throw;
        }
        if (!started.Success)
        {
            RestoreNativeHaggleAfterScript();
            throw new InvalidOperationException($"MTC rejected Sell-steal-move: {started.Message}");
        }
    }

    public async Task<bool> IsSellStealMoveRunningAsync(string currentAgentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        bool running = isScriptRunning is not null &&
                       await isScriptRunning("sell-steal-move-").WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!running)
        {
            RestoreNativeHaggleAfterScript();
        }
        return running;
    }

    public async Task<SellStealMoveResult> ReadSellStealMoveAsync(string currentAgentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        string results = SellStealMovePath(currentAgentId, results: true);
        SellStealMoveResult result = SellStealMoveScript.Read(
            System.IO.File.Exists(results) ? await System.IO.File.ReadAllLinesAsync(results, cancellationToken).ConfigureAwait(false) : []);
        System.IO.File.Delete(SellStealMovePath(currentAgentId, results: false));
        return result;
    }

    public async Task<bool> IsMassUpgradeRunningAsync(string currentAgentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        bool running = isMassUpgradeRunning is not null &&
                       await isMassUpgradeRunning().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!running)
        {
            RestoreNativeHaggleAfterScript();
        }
        return running;
    }

    public async Task StopScriptByNameAsync(string currentAgentId, string scriptFileName, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        if (stopScriptByName is not null)
        {
            MtcRpcActionResult stopped = await stopScriptByName(scriptFileName).WaitAsync(cancellationToken).ConfigureAwait(false);
            TWXProxy.Core.GlobalModules.DebugLog($"[Script] stop '{scriptFileName}': {(stopped.Success ? "ok" : "failed")} {stopped.Message}\n");
        }
        RestoreNativeHaggleAfterScript();
    }

    public async Task<bool> IsMassColoniseRunningAsync(string currentAgentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        if (isMassColoniseRunning is null ||
            !await isMassColoniseRunning().WaitAsync(cancellationToken).ConfigureAwait(false))
        {
            _coloniseStoppedSince = null;
            return false;
        }
        // The script can end up single-stepping the autopilot and waiting at "Stop in this sector?", which nothing answers
        // (2026-12-17 17:05: the CEO sat there over 20 minutes). Alien reports redraw the prompt, so time it here.
        MtcServerPrompt? latest = GetRecentPromptObservations()
            .Where(prompt => !prompt.IsPresenceHeartbeat)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        if (latest is null || !latest.Text.Contains("Stop in this sector", StringComparison.OrdinalIgnoreCase))
        {
            _coloniseStoppedSince = null;
            return true;
        }
        _coloniseStoppedSince ??= DateTimeOffset.UtcNow;
        if (DateTimeOffset.UtcNow - _coloniseStoppedSince < TimeSpan.FromSeconds(45) || stopScriptByName is null)
        {
            return true;
        }
        _coloniseStoppedSince = null;
        TWXProxy.Core.GlobalModules.DebugLog("[Planet] Mass Colonise is stalled at a sector stop; stopping the script.\n");
        await stopScriptByName("2-masscolonise--twx30-scripts-pack2.ts").WaitAsync(cancellationToken).ConfigureAwait(false);
        // Stopping the script lets the watchdog answer the prompt too: a second "Y" lands on the Command prompt and opens
        // the NavPoint menu (2026-12-18 05:56: the CEO sat in it). Answer only if the prompt is still the newest one.
        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
        MtcServerPrompt? after = GetRecentPromptObservations()
            .Where(prompt => !prompt.IsPresenceHeartbeat)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        if (after is not null && after.Text.Contains("Stop in this sector", StringComparison.OrdinalIgnoreCase))
        {
            await submitCommand("Y", false).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    private DateTimeOffset? _coloniseStoppedSince;

    public async Task<bool> IsWorldTradeModeRunningAsync(
        string currentAgentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        return await isWorldTradeModeRunning()
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RefreshCimAsync(
        string currentAgentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(currentAgentId);
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "Live CIM refresh is disabled until the MTC session authorizes the request.");
        }
        if (!isAtCommandPrompt())
        {
            throw new InvalidOperationException(
                "Live CIM refresh requires the TradeWars Command prompt.");
        }

        DateTime previousPortCim = getLastPortCim();
        await RunCimScriptAsync("utilities/MTC_PortCIM.ts", cancellationToken).ConfigureAwait(false);
        if (getLastPortCim() <= previousPortCim)
        {
            throw new InvalidOperationException(
                "The port CIM request returned without recording a fresh port-data batch.");
        }

        // Warps do not change: once a session, then every few hours, is enough. Port prices do (observed 2026-12-02: the
        // CEO spent 5.5 minutes every half hour on CIM, 2 min 22 s of it re-reading the same warps).
        // The warps survive a restart in the database: the marker file keeps the six hours across restarts (each restart was costing a 10-minute warp dump, 2026-12-09).
        string warpMarker = System.IO.Path.Combine(LLMSurvivingProxyAgent.Runtime.AgentStatePaths.Feedback, "warp-cim-" + currentAgentId + ".txt");
        if (_lastWarpCimAt == DateTimeOffset.MinValue && System.IO.File.Exists(warpMarker))
        {
            _lastWarpCimAt = new DateTimeOffset(System.IO.File.GetLastWriteTimeUtc(warpMarker), TimeSpan.Zero);
        }
        if (DateTimeOffset.UtcNow - _lastWarpCimAt >= WarpCimInterval)
        {
            await RunCimScriptAsync("utilities/MTC_WarpCIM.ts", cancellationToken).ConfigureAwait(false);
            _lastWarpCimAt = DateTimeOffset.UtcNow;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(warpMarker)!);
                System.IO.File.WriteAllText(warpMarker, _lastWarpCimAt.ToString("O"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static readonly TimeSpan WarpCimInterval = TimeSpan.FromDays(7); // warps never change within a game; the dump blocks a member ~10 minutes (01, 2026-12-12)
    private DateTimeOffset _lastWarpCimAt = DateTimeOffset.MinValue;

    private async Task RunCimScriptAsync(string script, CancellationToken cancellationToken)
    {
        DateTimeOffset submittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult result = await runCimScript(script)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the TWX CIM script '{script}': {result.Message}");
        }

        await waitForCimCompletion(submittedAt, cancellationToken).ConfigureAwait(false);
    }

    private void EnsureRefurbActionApproved(int portClass)
    {
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException(
                "Refurb menu actions are disabled until MTC action approval is enabled.");
        }
        if (portClass is not (0 or 9))
        {
            throw new ArgumentOutOfRangeException(
                nameof(portClass),
                "Only verified Class 0 ports and StarDock are allowlisted for Refurb.");
        }
    }

    private async Task SubmitRefurbInputAsync(
        string input,
        CancellationToken cancellationToken)
    {
        MtcRpcActionResult result = await submitCommand(input, false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the fixed Refurb menu input: {result.Message}");
        }
    }

    private static bool TryParseRefurbQuote(
        IReadOnlyList<MtcServerPrompt> lines,
        DateTimeOffset submittedAt,
        int sector,
        int portClass,
        out AutonomousRefurbQuote? quote)
    {
        (int Cost, int Available, DateTimeOffset Timestamp)? holds = null;
        (int Cost, int Available, DateTimeOffset Timestamp)? fighters = null;
        (int Cost, int Available, DateTimeOffset Timestamp)? shields = null;
        foreach (MtcServerPrompt line in lines)
        {
            if (line.Timestamp < submittedAt ||
                DateTimeOffset.UtcNow - line.Timestamp > RefurbQuoteTimeout)
            {
                continue;
            }

            string[] words = line.Text.Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                continue;
            }

            string row = words[0].TrimEnd(':', '.').ToUpperInvariant();
            if (row == "A" &&
                TryReadQuoteNumbers(
                    words,
                    costWord: 5,
                    quantityWord: 10,
                    out int holdCost,
                    out int holdCount))
            {
                holds = (holdCost, holdCount, line.Timestamp);
            }
            else if (row == "B" &&
                     TryReadQuoteNumbers(words, costWord: 4, quantityWord: 8, out int fighterCost, out int fighterCount))
            {
                fighters = (fighterCost, fighterCount, line.Timestamp);
            }
            else if (row == "C" &&
                     TryReadQuoteNumbers(words, costWord: 5, quantityWord: 9, out int shieldCost, out int shieldCount))
            {
                shields = (shieldCost, shieldCount, line.Timestamp);
            }
        }

        if (holds is { } h && fighters is { } f && shields is { } s)
        {
            quote = new AutonomousRefurbQuote(
                sector,
                portClass,
                h.Cost,
                h.Available,
                f.Cost,
                f.Available,
                s.Cost,
                s.Available,
                new[] { h.Timestamp, f.Timestamp, s.Timestamp }.Max());
            return true;
        }

        quote = null;
        return false;
    }

    private static bool TryReadQuoteNumbers(
        IReadOnlyList<string> words,
        int costWord,
        int quantityWord,
        out int cost,
        out int quantity)
    {
        cost = 0;
        quantity = 0;
        return words.Count >= Math.Max(costWord, quantityWord) &&
            TryParseQuoteInteger(words[costWord - 1], out cost) &&
            TryParseQuoteInteger(words[quantityWord - 1], out quantity) &&
            cost > 0 &&
            quantity >= 0;
    }

    private static bool TryParseQuoteInteger(string text, out int value) =>
        int.TryParse(
            text.Trim('$', ',', ':').Replace(",", string.Empty, StringComparison.Ordinal),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out value);

    private async Task WaitForServerLineAfterAsync(
        DateTimeOffset submittedAt,
        CancellationToken cancellationToken)
    {
        if (getRecentServerLines is null)
        {
            throw new InvalidOperationException(
                "MTC cannot verify that the Refurb purchase received a server response.");
        }

        DateTimeOffset deadline = submittedAt + StarDockPromptTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (getRecentServerLines().Any(line => line.Timestamp > submittedAt))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken)
                .ConfigureAwait(false);
        }

        throw new TimeoutException(
            "MTC did not observe a server response to the Refurb purchase; the menu was left open.");
    }

    private void ValidateAgentId(string currentAgentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentAgentId);
        if (!string.Equals(currentAgentId, agentId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Agent '{currentAgentId}' is not attached to the active MTC session.");
        }
    }
}
