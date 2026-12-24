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

internal sealed class MtcGameCommandSender(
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
    Func<string, Task<bool>>? isScriptRunning = null) :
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

            await MoveToSectorAsync(request.TargetSector.Value, cancellationToken)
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

            // An empty answer leaves the sector's fighters as they are; a number would replace the deployed count.
            await AnswerLatestPromptAsync(
                    "FighterDeployQuantity",
                    string.Empty,
                    "leave fighter deployment unchanged",
                    cancellationToken,
                    appendEnter: true)
                .ConfigureAwait(false);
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
            if (stalled is null || !QuitOptionOffered.IsMatch(stalled.Text) || IsCommandPromptText(stalled))
            {
                // Nothing to back out of (often the Command prompt itself); the caller reprocesses the prompt.
                TWXProxy.Core.GlobalModules.DebugLog(
                    $"[Watchdog] No quit key on stalled prompt '{(stalled?.Text ?? string.Empty).Trim()}'; nothing sent.\n");
                return;
            }

            TWXProxy.Core.GlobalModules.DebugLog($"[Watchdog] Backing out of stalled menu '{stalled.Text.Trim()}' with Q.\n");
            MtcRpcActionResult quit = await submitCommand("Q", false).WaitAsync(cancellationToken).ConfigureAwait(false);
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
        CancellationToken cancellationToken)
    {
        if (!isAtCommandPrompt())
        {
            throw new InvalidOperationException(
                "A sector move requires the TradeWars Command prompt.");
        }

        DateTimeOffset moveCommandSubmittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult moveResult = await submitCommand("M", false)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!moveResult.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the move command: {moveResult.Message}");
        }

        await WaitForMoveSectorPromptAsync(
            moveCommandSubmittedAt,
            cancellationToken).ConfigureAwait(false);

        DateTimeOffset targetSubmittedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult targetResult = await submitCommand(
                targetSector.ToString(CultureInfo.InvariantCulture),
                true)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!targetResult.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected the movement destination: {targetResult.Message}");
        }

        await PreventMultiHopMovementAsync(
            targetSubmittedAt,
            cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Answers the "Option? (A,D,I,R,P,S,?)" prompt shown on entering a sector guarded by another player's fighters:
    /// pays a toll when one is offered (cheap, no combat), otherwise retreats to the previous sector. Never attacks.
    /// A Y/N confirmation after the choice is accepted; the method returns at the next Command prompt.
    /// </summary>
    private sealed record SectorAssaultOrder(int Sector, int MaxWave, double MinRatio, DateTimeOffset Until);

    private SectorAssaultOrder? _sectorAssault;

    /// <summary>Orders the next rival-fighter encounter fought rather than paid or fled (see IAutonomousCombatOperations).</summary>
    public void ArmSectorAssault(string agentId, int sector, int maxWave, double minRatio, TimeSpan validFor)
    {
        ValidateAgentId(agentId);
        _sectorAssault = new SectorAssaultOrder(sector, Math.Max(1, maxWave), Math.Max(1.0, minRatio), DateTimeOffset.UtcNow + validFor);
    }

    /// <summary>The next wave of an assault, or null when our fighters no longer stand at the order's ratio over theirs.</summary>
    private static int? AssaultWave(SectorAssaultOrder order, long ours, long theirs)
    {
        if (theirs <= 0 || ours < theirs * order.MinRatio || ours - 1000 < 1)
        {
            return null;
        }
        long wave = Math.Min(Math.Min(order.MaxWave, ours - 1000), theirs + theirs / 2 + 100);
        return (int)Math.Max(1, Math.Min(wave, int.MaxValue));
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

    private async Task ResolveFighterEncounterAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MtcServerPrompt? latestPrompt = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        if (latestPrompt is null ||
            now - latestPrompt.Timestamp > MaximumPromptAge ||
            !TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latestPrompt.Text, out string surface) ||
            !string.Equals(surface, "FighterEncounter", StringComparison.OrdinalIgnoreCase))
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
        }
        bool attack = alienGuards is > 0 and { } guards &&
                      ourFighters is { } ours &&
                      ours >= guards * 3L + 2000 &&
                      (latestPrompt.Text.Contains("A,", StringComparison.OrdinalIgnoreCase) ||
                       !latestPrompt.Text.Contains('(', StringComparison.Ordinal));
        // An armed assault on a rival's guard fighters: fight while our fighters stay ahead by the order's ratio.
        SectorAssaultOrder? assault = _sectorAssault is { } armed && DateTimeOffset.UtcNow < armed.Until ? armed : null;
        int assaultRoundsLeft = 0;
        int assaultWave = 0;
        if (!attack && assault is not null && LatestFighterOdds(tollWindowStart) is { } firstOdds &&
            AssaultWave(assault, firstOdds.Ours, firstOdds.Theirs) is { } firstWave)
        {
            attack = true;
            assaultWave = firstWave;
            assaultRoundsLeft = 6;
        }
        string choice = attack ? "A" : tollOffered ? "P" : "R";
        int attackWave = assaultWave > 0 ? assaultWave : attack ? Math.Min(ourFighters!.Value - 1000, alienGuards!.Value * 3 + 50) : 0;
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
                if (LatestFighterOdds(submittedAt) is { } nowOdds && AssaultWave(assault, nowOdds.Ours, nowOdds.Theirs) is { } nextWave)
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
            // Guards survived the wave: the option list comes back; pay or retreat this time.
            if (attack && attackWave == 0 &&
                TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string againSurface) &&
                string.Equals(againSurface, "FighterEncounter", StringComparison.OrdinalIgnoreCase))
            {
                attack = false;
                MtcRpcActionResult fallback = await submitCommand(tollOffered ? "P" : "R", false)
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!fallback.Success)
                {
                    throw new InvalidOperationException($"MTC rejected the fighter-encounter response: {fallback.Message}");
                }
                continue;
            }
            // The toll is confirmed with "Do you want to pay it?" (no "(Y/N)" suffix on this server).
            if ((prompt.Text.Contains("(Y/N)", StringComparison.OrdinalIgnoreCase) ||
                 prompt.Text.Contains("Do you want to pay it", StringComparison.OrdinalIgnoreCase)) &&
                confirmations < 2)
            {
                confirmations++;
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
        CancellationToken cancellationToken)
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
            "gosub :Gather~Gather",
            "halt",
            "",
            "include \"..\\includes\\aliases\\pink-scripts-scripts3-include\\header.ts\"",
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
        }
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
               trimmed[^1] is '?' or ':' or ']' or ')' &&
               // A plotted course ("503 > (2321) > (2291)") ends in ')' but asks nothing.
               !CoursePathLine.IsMatch(trimmed);
    }

    private static readonly Regex CoursePathLine =
        new(@"^\s*\(?\d+\)?(?:\s*>\s*\(?\d+\)?)+$", RegexOptions.Compiled);

    private static readonly Regex FighterReportLine = new(
        @"^\s*(?:Received from|>|Deployed Fighters Report|Fighters? \w+ in sector)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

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
            !FighterReportLine.IsMatch(text));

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
        TimeSpan? timeout = null)
    {
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException($"{description} requires MTC action approval.");
        }

        // A prompt the game prints twice (a wormhole or radio message mid-dialog) can make a "Q" meant for a sub-menu reach the
        // main Command prompt, which quits the game: "<Quit>" then "Confirmed? (Y/N)?" (observed 2026-11-27: the capture
        // pilot sat at that question after setting an avoided sector). Every dialog declines it first.
        // Last, so a dialog's own [Pause] step wins: any other pause is continued. This server pauses after the StarDock
        // landing art, which left all six members of a new corp parked there (2026-12-17).
        steps = [StrayQuitGuard, .. steps, new(new Regex(@"^\s*\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 40)];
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
                if (PlanetCommandPrompt.IsMatch(prompt.Text))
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
            if (!answered && prompt.Text.Contains("Stop in this sector", StringComparison.OrdinalIgnoreCase) && autopilotDeclines < 3)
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
            if (!answered)
            {
                // Never leave the session parked in a submenu: when the prompt offers a quit key, back out first.
                bool backedOut = false;
                if (QuitOptionOffered.IsMatch(prompt.Text))
                {
                    // A typed-number prompt ("Land on which planet <Q to abort> ?") needs Enter after the Q: without it the Q sat in the
                    // input line and every later cycle added another (01, 2026-12-08: "? QQQQ").
                    bool typedPrompt = Regex.IsMatch(prompt.Text, @"which planet|Q to abort", RegexOptions.IgnoreCase);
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
    private static readonly Regex SectorPlanetEntry = new(@"\((?<letter>[A-Z])\)\s+(?<name>.+?)\s*$", RegexOptions.Compiled);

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
                if (inPlanets && SectorPlanetEntry.Match(text) is { Success: true } planet)
                {
                    planets.Add(planet.Groups["name"].Value);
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
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Sheltering in port");
        using IDisposable haggleSuspended = SuspendNativeHaggleForDialog("Sheltering in port");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool held = false;
        bool Released() => (getRecentServerLines?.Invoke() ?? [])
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
        EnsureAtCommandPromptFor("Buying Fuel Ore");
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

    private static readonly Regex QuitOptionOffered =
        new(@"[(,]\s*Q\s*[,)=]|<Q\b|\[Q\]|\bQ to |Q=Quit|Which ship are you interested in|<StarDock>|<Shipyards>", RegexOptions.Compiled);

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

    /// <summary>
    /// Sets Computer, Personal Settings, (7) Silence ALL messages (user, 2026-12-22: C N 7 toggles it; useful during a
    /// fighter-report flood, not for long, since it hides every message). The menu shows the current state; 7 is pressed only
    /// when it differs. Returns the state the menu showed last, or null when it never showed.
    /// </summary>
    public async Task<bool?> SetMessageSilenceAsync(
        string agentId,
        bool silenced,
        CancellationToken cancellationToken = default)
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

    public async Task SendFederationMessageAsync(
        string agentId,
        string message,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        ValidateGameText(message, 155, nameof(message));
        EnsureAtCommandPromptFor("Sending a Federation comm-link message");
        MtcRpcActionResult opened = await submitCommand("`", false).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!opened.Success)
        {
            throw new InvalidOperationException($"MTC rejected the Federation comm-link key: {opened.Message}");
        }
        await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken).ConfigureAwait(false);
        MtcRpcActionResult sent = await submitCommand(message, true).WaitAsync(cancellationToken).ConfigureAwait(false);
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
        EnsureAtCommandPromptFor("Sending a sub-space message");
        MtcRpcActionResult opened = await submitCommand("'", false).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!opened.Success)
        {
            throw new InvalidOperationException($"MTC rejected the sub-space radio key: {opened.Message}");
        }
        await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken).ConfigureAwait(false);
        MtcRpcActionResult sent = await submitCommand(message, true).WaitAsync(cancellationToken).ConfigureAwait(false);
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
        bool classZeroPort = false)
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
                    // Each hold costs a little more than the last: budget 40% at 1.5x the current price.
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
                    int holds = (int)Math.Clamp(budget * 4 / 10 / Math.Max(1, holdCost * 3 / 2), 0, holdAvailable);
                    spent += (long)holds * holdCost * 3 / 2;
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
        string productNumber = ((int)product).ToString(CultureInfo.InvariantCulture);
        string productLetter = ProductName(product)[..1];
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
                new(new Regex(@"\b1\b.*\b2\b.*\b3\b|\(F\)uel|\(E\)quip|which (?:product|item|cargo)", RegexOptions.IgnoreCase),
                    (match, _) => match.Value.Contains('1', StringComparison.Ordinal) ? productNumber : productLetter,
                    MaxUses: 2),
                new(new Regex(@"How many (?:holds|units|cargo holds)", RegexOptions.IgnoreCase),
                    (_, _) => holds.ToString(CultureInfo.InvariantCulture),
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
            : lines.Any(text => text.Contains("aren't that many", StringComparison.OrdinalIgnoreCase)) ? StealOutcome.NotEnoughProduct
            : StealOutcome.Unknown;
        return new StealResult(outcome, holds, lines);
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
        EnsureAtCommandPromptFor("Transporting to another ship");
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
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        int defending = -1;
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
                        return defending.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true,
                    FromServerLine: true),
                new(new Regex(@"\(C\)orporate|Corporate or Personal", RegexOptions.IgnoreCase), (_, _) => "C", FromServerLine: true),
                new(new Regex(@"\(D\)efensive|Offensive or|\(T\)oll", RegexOptions.IgnoreCase), (_, _) => "D", FromServerLine: true)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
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

    public async Task<IReadOnlyList<string>> ClearCargoHoldsAsync(
        string agentId,
        bool jettisonRemainder,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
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
                string.Join(" / ", result.Lines.Select(line => line.Text.Trim()).Where(text => text.Length > 0).TakeLast(4)));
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

    public async Task<PlanetReport> LandOnPlanetAsync(
        string agentId,
        string planetName,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        await EnsureAtCommandPromptForAsync("Landing on a planet", cancellationToken).ConfigureAwait(false);
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string landingListSeen = string.Empty;
        bool notListed = false;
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
                        if (FindPlanetNumber(listed, planetName) is { } number)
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
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text) || (notListed && IsCommandPromptText(prompt)),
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
                        int wave = AssaultWave(order, oursLeft ?? shownMax, theirsLast ?? 0) ?? Math.Min(shownMax, maxWave);
                        wave = Math.Clamp(wave, 1, shownMax);
                        sent += wave;
                        return wave.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true, MaxUses: 8),
                new(PlanetFightOptionPrompt, (_, _) =>
                    {
                        if (LatestFighterOdds(startedAt) is { } odds)
                        {
                            (oursLeft, theirsLast) = ((int)Math.Min(odds.Ours, int.MaxValue), (int)Math.Min(odds.Theirs, int.MaxValue));
                            if (AssaultWave(order, odds.Ours, odds.Theirs) is null)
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
                            if (AssaultWave(order, maxWave, shown) is null)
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
            PowerHops = powerHops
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

    // ---------------------------------------------------------------------------------------------------------------
    // Alien combat: read the encounter, attack one wave at a time, and parse the server's report. Only Ferrengi or
    // other aliens are ever attacked.
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly Regex SectorAlienGuardLine =
        new(@"^\s*Fighters\s*:\s*(?<n>[\d,]+)\s*\((?:the Ferrengi|[^)]*\baliens?\b)[^)]*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RivalFightersLine =
        new(@"^\s*Fighters\s*:\s*(?<n>[\d,]+)\s*\((?<who>[^)]*)\)\s*(?:\[(?<mode>[^\]]+)\])?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatOddsLine =
        new(@"Your fighters:\s*(?<ours>[\d,]+)\s*vs\.\s*theirs:\s*(?<theirs>[\d,]+)", RegexOptions.Compiled);
    private static readonly Regex AlienShipLine =
        new(@"^\s*(?<kind>Ferrengi|Aliens)\s*:\s*(?<name>.+?),\s*(?:with|w/)\s*(?<fighters>[\d,]+)\s*ftrs", RegexOptions.Compiled);
    private static readonly Regex AlienShipTypeLine =
        new(@"^\s*in\s+(?<ship>.+?)\s*\((?<type>[^)]+)\)\s*$", RegexOptions.Compiled);
    private static readonly Regex CombatShieldLine =
        new(@"Combat scanners show enemy shields at\s*(?<pct>\d+)%", RegexOptions.Compiled);
    private static readonly Regex CombatWavePrompt =
        new(@"How many fighters do you wish to use \(0 to (?<max>[\d,]+)\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatLostLine =
        new(@"You lost\s*(?<lost>[\d,]+)\s*fighter\(s\),\s*(?<left>[\d,]+)\s*remain", RegexOptions.Compiled);
    private static readonly Regex CombatKilledLine =
        new(@"You destroyed\s*(?<killed>[\d,]+)\s*enemy fighters,\s*(?<left>[\d,]+)\s*remain", RegexOptions.Compiled);
    private static readonly Regex CombatBountyLine =
        new(@"received\s*(?<credits>[\d,]+)\s*Bounty Credits", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatLootLine =
        new(@"credits worth\s*(?<credits>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatExperienceLine =
        new(@"you receive\s*(?<exp>[\d,]+)\s*experience point", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatAlignmentLine =
        new(@"alignment went (?<dir>up|down) by\s*(?<n>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // A 100-fighter probe on an empty Breen Scout only made it warp out ("Ripa Ciavon warps out of the sector!"), so
    // wear-down capture does not work; an empty ship's force-shield absorbed 630-982 fighters, so 2,500 kills it
    // (salvage, bounty, alignment) without spending a full wave.
    private const int ZeroFighterProbe = 2_500;
    private static readonly Regex FledToSectorLine =
        new(@"You fled (?:from .+?|in your Escape Pod) to sector (?<sector>\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AttackOddsPattern =
        new(@"\((?<ours>[\d,]+)-(?<theirs>[\d,]+)\)", RegexOptions.Compiled);
    private static readonly Regex AttackTargetPrompt =
        new(@"Attack\s.+\(Y/N\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static int? ParseCombatNumber(string text) =>
        int.TryParse(text.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.None,
            CultureInfo.InvariantCulture, out int value)
            ? value
            : null;

    public CombatEncounterState ReadCombatEncounter(string agentId)
    {
        ValidateAgentId(agentId);
        DateTimeOffset oldest = DateTimeOffset.UtcNow.AddMinutes(-2);
        MtcServerPrompt[] lines = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= oldest)
            .ToArray();
        int? ours = null;
        int? theirs = null;
        string? name = null;
        string? type = null;
        bool alien = false;
        for (int index = lines.Length - 1; index >= 0; index--)
        {
            string text = lines[index].Text;
            if (ours is null && CombatOddsLine.Match(text) is { Success: true } odds)
            {
                ours = ParseCombatNumber(odds.Groups["ours"].Value);
                theirs = ParseCombatNumber(odds.Groups["theirs"].Value);
            }
            if (name is null && AlienShipLine.Match(text) is { Success: true } ship)
            {
                alien = true;
                name = ship.Groups["name"].Value.Trim();
                theirs ??= ParseCombatNumber(ship.Groups["fighters"].Value);
                if (index + 1 < lines.Length && AlienShipTypeLine.Match(lines[index + 1].Text) is { Success: true } shipType)
                {
                    type = shipType.Groups["type"].Value.Trim();
                }
            }
            if (text.Contains("Ferrengi", StringComparison.OrdinalIgnoreCase))
            {
                alien = true;
            }
            if (ours is not null && name is not null)
            {
                break;
            }
        }

        return new CombatEncounterState(ours, theirs, name, type, alien);
    }

    // Game X sector displays list alien pilots under their race ("Bajoran : ...", "Maquis  : ..."), players under
    // "Traders", Federation patrols under "Federals". Continuation pilots are indented without a label.
    private static readonly Regex SectorPilotLine =
        new(@"^(?:(?<label>[A-Za-z' ]+?)\s*:\s*)?(?<pilot>[A-Z][^,]*?),\s*w/\s*(?<fighters>[\d,]+)\s*ftrs", RegexOptions.Compiled);
    private static readonly Regex SectorHeaderLine =
        new(@"^Sector\s*:\s*(?<sector>\d+)\s+in\s+(?<region>.+?)\.?\s*$", RegexOptions.Compiled);
    private static readonly HashSet<string> NonAlienSectorLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Traders", "Federals", "Ports", "Planets", "Fighters", "Mines", "Beacon", "NavHaz", "Ships"
    };
    private static readonly string[] PilotRanks =
    [
        // Longer ranks first so "Menace 1st Class" wins over "Menace".
        "Nuisance 3rd Class", "Nuisance 2nd Class", "Nuisance 1st Class", "Menace 3rd Class", "Menace 2nd Class",
        "Menace 1st Class", "Smuggler 3rd Class", "Smuggler 2nd Class", "Smuggler 1st Class", "Smuggler Savant",
        "Galactic Scourge", "Enemy of the State", "Enemy of the People", "Enemy of Humankind", "Heinous Overlord",
        "Prime Evil", "Robber", "Terrorist", "Pirate", "Infamous", "Notorious", "Dread", "Annoyance", "Menace",
        "Nuisance", "Smuggler", "Civilian", "Private 1st Class", "Private", "Lance Corporal", "Corporal",
        "Staff Sergeant", "Gunnery Sergeant", "1st Sergeant", "Sergeant Major", "Sergeant", "Chief Warrant Officer",
        "Warrant Officer", "Ensign", "Lieutenant J.G.", "Lieutenant Commander", "Lieutenant", "Commander",
        "Captain", "Commodore", "Rear Admiral", "Vice Admiral", "Fleet Admiral", "Admiral"
    ];

    // "[Offensive]" race fighters attack on entry (observed 2026-11-27: "Fighters: 2,000 (The Klingons) [Offensive]" in
    // a holo scan, then a HoloShip warped in and was destroyed); "[Defensive]" ones block. Both mark a race's territory.
    private static readonly Regex RaceSpaceHeader =
        new(@"^\s*Sector\s*:\s*\d+\s+in\s+(?!uncharted\b)(?!The Federation\b)[A-Za-z' -]+?\s+Space\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DefensiveAlienFightersLine =
        new(@"^\s*Fighters\s*:\s*(?<count>[\d,]+)\s*\((?<owner>[^)]+)\)\s*\[(?:Defensive|Offensive)\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PortInvestPrompt =
        new(@"How many units do you want to invest\?\s*\((?<max>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanetTradeSellPrompt =
        // "How many units of Organics do you want to sell [2970]?" - the game's own wording. The old pattern excluded "do you want", so this
        // prompt fell through to the buy rule and every planetary sale was answered 0 (found 2026-12-08 when the user sold the Organics by hand).
        new(@"How many units of (?<product>Fuel Ore|Organics|Equipment) do you want to sell(?:[^\[\r\n]*\[(?<max>[\d,]+)\])?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanetTradeBuyPrompt =
        new(@"How many units of (?<product>Fuel Ore|Organics|Equipment) do you want(?! to sell)(?:[^\[\r\n]*\[(?<max>[\d,]+)\])?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanetTradeAgreedLine =
        new(@"Agreed,\s*(?<units>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanetTradeBuyingPercent =
        new(@"(?<product>Fuel Ore|Organics|Equipment)\s+Buying\s+(?:\S+\s+)?(?<pct>\d+)\s*%", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static PlanetProduct PlanetProductFromName(string name) => name.ToUpperInvariant() switch
    {
        "FUEL ORE" => PlanetProduct.FuelOre,
        "ORGANICS" => PlanetProduct.Organics,
        _ => PlanetProduct.Equipment
    };

    public async Task<PlanetPortTradeResult> NegotiatePlanetTradeAsync(
        string agentId,
        int planetNumber,
        IReadOnlyDictionary<PlanetProduct, int> sell,
        IReadOnlyDictionary<PlanetProduct, int> buy,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (planetNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(planetNumber));
        }

        EnsureAtCommandPromptFor("Planetary trade agreement");
        using IDisposable haggleSuspended = SuspendNativeHaggleForDialog("Planetary trade agreement");
        // Each product question answered, in the order the game asked it: the "Agreed, N" lines follow the same order.
        var answered = new List<(PlanetProduct Product, bool Buying)>();
        string Answer(Match match, IReadOnlyDictionary<PlanetProduct, int> wanted, bool buying)
        {
            PlanetProduct product = PlanetProductFromName(match.Groups["product"].Value);
            int quantity = wanted.TryGetValue(product, out int requested) ? Math.Max(0, requested) : 0;
            if (match.Groups["max"].Success)
            {
                int max = int.Parse(match.Groups["max"].Value.Replace(",", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture);
                quantity = Math.Min(quantity, max);
            }
            if (quantity > 0)
            {
                answered.Add((product, buying));
            }
            return quantity.ToString(CultureInfo.InvariantCulture);
        }

        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Planetary trade agreement",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"Registry# and Planet Name", RegexOptions.IgnoreCase),
                    (_, _) => planetNumber.ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true),
                // The prompt itself reads "Negotiate agreement with which planet <Q to abort> ?" under the registry list: the header above
                // is not a prompt, so the planet number was never sent and the run backed out (01 at 02:24, 2026-12-08).
                new(new Regex(@"with which planet", RegexOptions.IgnoreCase),
                    (_, _) => planetNumber.ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true, MaxUses: 2),
                new(PlanetTradeSellPrompt, (match, _) => Answer(match, sell, buying: false), AppendEnter: true, MaxUses: 4),
                new(PlanetTradeBuyPrompt, (match, _) => Answer(match, buy, buying: true), AppendEnter: true, MaxUses: 4),
                // Anything else the agreement asks (a percentage, a confirmation) is declined.
                new(new Regex(@"\(Y/N\)|\[Y/N\]|\[N\]\s*\?", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 3),
                new(new Regex(@"Your offer \[", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsCommandPromptText,
            cancellationToken,
            TimeSpan.FromSeconds(45)).ConfigureAwait(false);

        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        var sold = new Dictionary<PlanetProduct, int>();
        var bought = new Dictionary<PlanetProduct, int>();
        var percent = new Dictionary<PlanetProduct, int>();
        // The agreement lists each product's buying percentage before its questions.
        foreach (string text in lines)
        {
            if (PlanetTradeBuyingPercent.Match(text) is { Success: true } percentMatch)
            {
                percent[PlanetProductFromName(percentMatch.Groups["product"].Value)] =
                    int.Parse(percentMatch.Groups["pct"].Value, CultureInfo.InvariantCulture);
            }
        }
        // "Agreed, N" follows each answered question: the i-th agreed line belongs to the i-th answered product.
        string[] agreed = lines.Where(text => PlanetTradeAgreedLine.IsMatch(text)).ToArray();
        if (agreed.Length == answered.Count)
        {
            for (int i = 0; i < agreed.Length; i++)
            {
                int units = int.Parse(PlanetTradeAgreedLine.Match(agreed[i]).Groups["units"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                    CultureInfo.InvariantCulture);
                var target = answered[i].Buying ? bought : sold;
                target[answered[i].Product] = target.GetValueOrDefault(answered[i].Product) + units;
            }
        }
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PlanetTrade] planet {planetNumber}: sold {string.Join(", ", sold.Select(pair => $"{pair.Value} {pair.Key}"))}; " +
            $"bought {string.Join(", ", bought.Select(pair => $"{pair.Value} {pair.Key}"))}; " +
            $"answered {answered.Count}: {string.Join(" / ", lines.TakeLast(10))}\n");
        return new PlanetPortTradeResult(sold, bought, percent, lines);
    }

    public async Task<TransWarpOutcome> PlanetaryTransWarpAsync(
        string agentId,
        int targetSector,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (targetSector <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetSector));
        }

        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        PlanetDialogResult? result = null;
        try
        {
        result = await RunPlanetDialogAsync(
            $"Planetary TransWarp to {targetSector}",
            "C",
            false,
            [
                // Citadel menu: P is Planetary TransWarp; the second citadel prompt (after the jump) is left with Q.
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) => "P", MaxUses: 1),
                // "What sector do you want to warp this planet to? (Q to Abort)" ends in a bracket, which the old pattern never
                // matched: every planetary trade on 2026-12-06 stopped here and backed out with Q.
                new(new Regex(@"warp this planet to|\bsector\b.*[?:\])]\s*$", RegexOptions.IgnoreCase),
                    (_, _) => targetSector.ToString(CultureInfo.InvariantCulture),
                    AppendEnter: true, MaxUses: 2),
                // Only a planet without a citadel asks this, so it is not the planet meant (01 landed on "Farm 20520-1", 2026-12-12): back out.
                new(new Regex(@"Do you wish to construct", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 1),
                // No locating beam at the target: never jump blind.
                new(new Regex(@"blind", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 1),
                // A locked beam: "All Systems Ready, shall we engage?" - one key, as for the ship's own beam. Eight planetary
                // trades on 2026-12-07 stopped here with no answer sent.
                new(new Regex(@"shall we engage", RegexOptions.IgnoreCase), (_, _) => PlanetDialogKeyOnly + "Y", MaxUses: 2),
                new(new Regex(@"\(Y/N\)|\[Y/N\]|\[N\]\s*\?|\[Y\]\s*\?", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 2),
                // Settled first: a redisplayed Citadel line got a Q that aborted the "What sector" question, and each further one
                // went on to leave the planet and then ask to quit the game (2026-12-12 18:22 and 18:24; Farm 2 stayed away).
                new(new Regex(@"Citadel command", RegexOptions.IgnoreCase), (_, _) => "Q", MaxUses: 3, SettleFirst: true)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken,
            TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or TimeoutException)
        {
            // The planet jumped at 06:23 on 2026-12-08 ("Planet is now in sector 4477") and the dialog then stopped at a repeated Citadel
            // prompt: the run took it for a failed jump and never knew where the planet was. The game's own words decide.
            bool jumped = (getRecentServerLines?.Invoke() ?? [])
                .Any(line => line.Timestamp >= startedAt &&
                             Regex.IsMatch(line.Text, $@"(?:moved to sector|is now in sector)\s*{targetSector}"));
            if (!jumped)
            {
                throw;
            }
        }

        string[] lines = (result?.Lines ?? getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= startedAt)
            .Select(line => line.Text.Trim())
            .Where(text => text.Length > 0)
            .ToArray();
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PlanetTransWarp] to {targetSector}: {string.Join(" / ", lines.TakeLast(6))}\n");
        if (lines.Any(text => text.Contains("does not have a Planetary TransWarp", StringComparison.OrdinalIgnoreCase)))
        {
            return TransWarpOutcome.NoDrive;
        }
        if (lines.Any(text => text.Contains("not have enough Fuel Ore", StringComparison.OrdinalIgnoreCase)))
        {
            return TransWarpOutcome.NotEnoughFuel;
        }
        if (lines.Any(text => text.Contains("fighters must be", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("No locating beam", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("do not have any fighters in Sector", StringComparison.OrdinalIgnoreCase)))
        {
            return TransWarpOutcome.NoLocatorBeam;
        }
        // pgrid2 and ram-pgrid-driver wait for "Planetary TransWarp Drive Engaged!" (success) and "You are already in that sector!".
        return lines.Any(text => Regex.IsMatch(text, $@"(?:moved to sector|is now in sector)\s*{targetSector}\b") ||
                                 text.Contains("Planetary TransWarp Drive Engaged", StringComparison.OrdinalIgnoreCase) ||
                                 text.Contains("already in that sector", StringComparison.OrdinalIgnoreCase))
            ? TransWarpOutcome.Arrived
            : TransWarpOutcome.Refused;
    }
    public async Task<PortUpgradeResult> UpgradePortAsync(
        string agentId,
        int product,
        int units,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (product is < 1 or > 3 || units < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(product));
        }

        EnsureAtCommandPromptFor("Upgrading a port");
        bool productSent = false;
        bool amountSent = false;
        bool noPort = false;
        int invested = 0;
        int? maximum = null;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Port upgrade",
            "O",
            false,
            [
                // No port here: this would start building one; decline (construction is probed separately).
                new(new Regex(@"initiate construction", RegexOptions.IgnoreCase), (_, _) =>
                {
                    noPort = true;
                    return "N";
                }, MaxUses: 2),
                // The build menu that follows a construction offer: never answer it with a product number (the catch-all
                // below sent "1" to it, corp-b's CEO 2026-12-21, and the dialog then sat at the construction question).
                new(new Regex(@"What Class of port do you want to build", RegexOptions.IgnoreCase), (_, _) =>
                {
                    noPort = true;
                    return "Q";
                }, MaxUses: 2),
                new(PortInvestPrompt, (match, _) =>
                {
                    if (amountSent)
                    {
                        return "0";
                    }
                    amountSent = true;
                    maximum = ParseCombatNumber(match.Groups["max"].Value);
                    invested = Math.Clamp(units, 0, maximum ?? units);
                    return invested.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3),
                // The product menu (and its return after investing): the product once, then Q to leave.
                new(new Regex(@"\?\s*$|:\s*$", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!productSent)
                    {
                        productSent = true;
                        return product.ToString(CultureInfo.InvariantCulture);
                    }
                    return "Q";
                }, MaxUses: 4)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[PortUpgrade] product {product} units {units} (max {maximum}) invested {invested} noPort={noPort}: {string.Join(" / ", lines.TakeLast(12))}\n");
        return new PortUpgradeResult(invested, maximum, noPort, lines);
    }

    public async Task<bool> AcceptAvoidedWarpAsync(string agentId, int sector, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        MtcServerPrompt? latestPrompt = GetRecentPromptObservations()
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        string marked = $"marked sector {sector.ToString(CultureInfo.InvariantCulture)} to be avoided";
        bool namesSector = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => latestPrompt is null || line.Timestamp >= latestPrompt.Timestamp.AddSeconds(-5))
            .Any(line => line.Text.Contains(marked, StringComparison.OrdinalIgnoreCase));
        if (latestPrompt is null ||
            !TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latestPrompt.Text, out string surface) ||
            !string.Equals(surface, "WarpConfirmation", StringComparison.OrdinalIgnoreCase) ||
            !namesSector ||
            // The question was already answered (the watchdog declines within seconds): a "Y" now lands on the Command
            // prompt and opens a menu (2026-12-18: 06's NavPoint screens).
            isAtCommandPrompt())
        {
            return false;
        }
        TWXProxy.Core.GlobalModules.DebugLog($"[WarpConfirmation] entering avoided sector {sector} for a yard fetch." + "\n");
        MtcRpcActionResult result = await submitCommand("Y", false).WaitAsync(cancellationToken).ConfigureAwait(false);
        return result.Success;
    }

    private static readonly Regex DeployedFighterRow =
        new(@"^\s*(?<sector>\d+)\s+[\d,.]+[TMB]?\s+(?:Corp|Personal)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DeployedFighterTotal =
        new(@"^\s*[\d,.]+[TMB]?\s+Total\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<IReadOnlyList<int>> ReadDeployedFighterSectorsAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("The deployed fighter display");
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException("The deployed fighter display requires MTC action approval.");
        }
        // The list runs to well over a thousand lines, far past the recent-line buffer (observed 2026-11-29 23:10: the whole
        // display arrived, but the header and every early row had scrolled out by the "Total" line, and 0 sectors were read).
        // Collect the rows while they stream in instead.
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        MtcRpcActionResult sent = await submitCommand("G", false).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!sent.Success)
        {
            throw new InvalidOperationException($"MTC rejected the deployed fighter display: {sent.Message}");
        }
        var sectors = new HashSet<int>();
        DateTimeOffset readTo = startedAt;
        DateTimeOffset pauseAnsweredAt = DateTimeOffset.MinValue;
        bool totalSeen = false;
        DateTimeOffset keepAliveAt = startedAt;
        DateTimeOffset lastRowAt = startedAt;
        // The display pages at [Pause] and runs to 4,000+ sectors: a 60-second limit left the listing half read and the session parked
        // mid-display, and TWGS returned the ship to its menu four minutes later (observed 2026-12-06 on every refresh: 05 at 18:37 -> 18:41,
        // 19:03 -> 19:07, 19:23 -> 19:27). The read pages through to the end, and the session is left at the Command prompt.
        while (!totalSeen && DateTimeOffset.UtcNow - startedAt < TimeSpan.FromSeconds(720))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
            MtcServerPrompt[] fresh = (getRecentServerLines?.Invoke() ?? [])
                .Where(line => line.Timestamp >= readTo)
                .ToArray();
            foreach (MtcServerPrompt line in fresh)
            {
                if (DeployedFighterRow.Match(line.Text) is { Success: true } row &&
                    int.TryParse(row.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int sector) && sector > 0)
                {
                    sectors.Add(sector);
                    lastRowAt = DateTimeOffset.UtcNow;
                }
                totalSeen |= DeployedFighterTotal.IsMatch(line.Text);
            }
            if (fresh.Length > 0)
            {
                readTo = fresh.Max(line => line.Timestamp);
            }
            // Rows that stop coming mean the list is over or the session is gone: waiting out the full limit held 05 at the game
            // menu through four reconnects (2026-12-13 00:35-00:40).
            if (!totalSeen && DateTimeOffset.UtcNow - lastRowAt > TimeSpan.FromSeconds(90))
            {
                break;
            }
            // The grid lists fighters in ~24,000 sectors as one unpaged dump (2026-12-08: 3,000 rows a minute, ~7 minutes), and TWGS drops a
            // session that sends nothing for ~4 minutes (01 at 00:37 and 01:25, 05 at 01:57). A bare space every minute keeps it alive.
            if (DateTimeOffset.UtcNow - keepAliveAt > TimeSpan.FromSeconds(60))
            {
                keepAliveAt = DateTimeOffset.UtcNow;
                await submitCommand(string.Empty, true).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            MtcServerPrompt? waiting = GetRecentPromptObservations()
                .Where(prompt => prompt.Timestamp > pauseAnsweredAt && prompt.Timestamp >= startedAt)
                .OrderByDescending(prompt => prompt.Timestamp)
                .FirstOrDefault();
            if (waiting is not null && Regex.IsMatch(waiting.Text, @"\[Pause\]|Hit any key|--More--", RegexOptions.IgnoreCase))
            {
                pauseAnsweredAt = waiting.Timestamp;
                await submitCommand(string.Empty, true).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        // Past the "Total" line the display may still wait on a [Pause]: answer until the Command prompt is back.
        DateTimeOffset drainUntil = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < drainUntil)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            MtcServerPrompt? last = GetRecentPromptObservations()
                .Where(prompt => !prompt.IsPresenceHeartbeat)
                .OrderByDescending(prompt => prompt.Timestamp)
                .FirstOrDefault();
            if (last is null || IsMainCommandPromptText(last))
            {
                break;
            }
            if (Regex.IsMatch(last.Text, @"\[Pause\]|Hit any key|--More--", RegexOptions.IgnoreCase))
            {
                await submitCommand(string.Empty, true).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        TWXProxy.Core.GlobalModules.DebugLog($"[DeployedFighters] {sectors.Count} sectors listed (end of list {(totalSeen ? "seen" : "not seen")})." + "\n");
        return sectors.ToArray();
    }

    public IReadOnlyList<(DateTimeOffset At, string Text)> ReadRecentServerLines(string agentId)
    {
        ValidateAgentId(agentId);
        return (getRecentServerLines?.Invoke() ?? []).Select(line => (line.Timestamp, line.Text)).ToArray();
    }

    public IReadOnlyList<int> ReadHostileTerritorySectors(string agentId) =>
        ReadHostileTerritoryEvidence(agentId).Select(evidence => evidence.Sector).ToArray();

    public IReadOnlyList<HostileTerritoryEvidence> ReadHostileTerritoryEvidence(string agentId)
    {
        ValidateAgentId(agentId);
        DateTimeOffset oldest = DateTimeOffset.UtcNow.AddMinutes(-5);
        MtcServerPrompt[] lines = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= oldest)
            .ToArray();
        var hostile = new Dictionary<int, HostileTerritoryEvidence>();
        for (int index = 0; index < lines.Length; index++)
        {
            Match header = SectorHeaderLine.Match(lines[index].Text.Trim());
            if (!header.Success)
            {
                continue;
            }
            int sector = int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture);
            bool mined = lines.Skip(Math.Max(0, index - 5)).Take(Math.Min(5, index))
                .Any(line => line.Text.Contains("mine(s) detonate", StringComparison.OrdinalIgnoreCase));
            bool guarded = false;
            long raceFighters = 0;
            for (int next = index + 1; next < lines.Length && next <= index + 12; next++)
            {
                string text = lines[next].Text.Trim();
                // A holo scan lists every neighbour in one block with a single "Warps to Sector" at the end: the next
                // sector's header ends this one (observed 2026-11-28 12:32: one sector's 1,991 Dominion fighters marked
                // all five exits of 5380 as alien territory, and the CEO sat there with a ship in tow for half an hour).
                if (text.StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase) ||
                    SectorHeaderLine.IsMatch(text))
                {
                    break;
                }
                if (DefensiveAlienFightersLine.Match(text) is { Success: true } fighters &&
                    fighters.Groups["owner"].Value.StartsWith("The ", StringComparison.OrdinalIgnoreCase))
                {
                    guarded = true; // "(The Vulcans)", "(The Bajorans)": a race's territory, not a trader's.
                    if (long.TryParse(fighters.Groups["count"].Value.Replace(",", string.Empty, StringComparison.Ordinal),
                            NumberStyles.None, CultureInfo.InvariantCulture, out long count))
                    {
                        raceFighters = Math.Max(raceFighters, count);
                    }
                }
            }
            // "Sector  : 24989 in Klingons Space." - a race's own space, announced by "The Klingons are on the move!"
            // (Maniac's alien-hunt script marks these for the corp; observed 2026-11-27: a HoloShip died entering one).
            bool raceSpace = RaceSpaceHeader.IsMatch(lines[index].Text);
            if (mined || guarded || raceSpace)
            {
                // The most lasting reason wins; a later display of the same sector replaces an earlier one.
                hostile[sector] = raceSpace
                    ? new HostileTerritoryEvidence(sector, AvoidKind.RaceSpace, raceFighters)
                    : mined
                        ? new HostileTerritoryEvidence(sector, AvoidKind.Mines, raceFighters)
                        : new HostileTerritoryEvidence(sector, AvoidKind.RaceFighters, raceFighters);
            }
        }
        return hostile.Values.ToArray();
    }

    // "B" shows "Your Interdictor generator is now ON|OFF" then "Do you wish to change it? (Y/N)" (ls_Dock_Shopper's
    // ig_turn_it_on). A ship without one says "is not equipped with an Interdictor Generator!". User guidance
    // (2026-11-26): switch it on to hunt and off when not using it.
    private static readonly Regex InterdictorStateLine = new(
        @"Your Interdictor generator is now (?<state>ON|OFF)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<bool?> SetInterdictorAsync(string agentId, bool on, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Setting the Interdictor Generator");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        bool? before = null;
        bool changed = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Interdictor Generator",
            "B",
            false,
            [
                new(new Regex(@"Do you wish to change it\?", RegexOptions.IgnoreCase), (_, _) =>
                {
                    Match? state = (getRecentServerLines?.Invoke() ?? [])
                        .Where(line => line.Timestamp >= startedAt)
                        .Select(line => InterdictorStateLine.Match(line.Text))
                        .LastOrDefault(match => match.Success);
                    before = state is null ? null : string.Equals(state.Groups["state"].Value, "ON", StringComparison.OrdinalIgnoreCase);
                    changed = before is { } current && current != on;
                    return changed ? "Y" : "N";
                }),
                // Not the interdictor menu after all (a beam prompt) or a confirmation it should not answer yes to.
                new(new Regex(@"Beam to what sector\?", RegexOptions.IgnoreCase), (_, _) => "Q"),
                new(new Regex(@"ARE YOU SURE CAPTAIN", RegexOptions.IgnoreCase), (_, _) => "N"),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Interdictor] want={(on ? "ON" : "OFF")} before={before} changed={changed}: {string.Join(" / ", lines.TakeLast(8))}\n");
        if (lines.Any(line => line.Contains("not equipped with an Interdictor", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        Match? after = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= startedAt)
            .Select(line => InterdictorStateLine.Match(line.Text))
            .LastOrDefault(match => match.Success);
        // The state line comes before the question; after a "Y" the generator is the opposite of what it showed.
        return before is { } known
            ? (changed ? !known : known)
            : after is null ? null : string.Equals(after.Groups["state"].Value, "ON", StringComparison.OrdinalIgnoreCase);
    }

    // Computer V with sector 0 clears every avoid (TWX scripts send "cv0*yyq"); the caller re-adds the ones still
    // dangerous. Used when a previously avoided sector scans safe (user report, 2026-11-25).
    public async Task<IReadOnlyList<string>> ClearAvoidedSectorsAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Clearing avoided sectors");
        bool computerOpened = false;
        bool computerQuitSent = false;
        bool zeroSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Clear avoids",
            "C",
            false,
            [
                new(new Regex(@"Computer command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!computerOpened)
                    {
                        computerOpened = true;
                        return "V";
                    }
                    // Leave once the answer is in, and only once: a reprint (a corp radio message mid-dialog, observed
                    // 2026-11-28 19:36) used to use up the quit and leave the HoloShip idle at the Computer prompt; a
                    // second Q would reach the main Command prompt (Quit).
                    if (zeroSent && !computerQuitSent)
                    {
                        computerQuitSent = true;
                        return "Q";
                    }
                    return PlanetDialogSkip;
                }, MaxUses: 8),
                // "Which sector do you want to avoid? [0 clears voids]" comes first: its "clears" once matched the Y/N
                // step below, so Y went to the sector question and the dialog hung (observed 2026-11-28 after every
                // login; the stray Y then landed in the reconnect's name prompt and mangled the login).
                new(new Regex(@"Which sector do you want to avoid|clears voids", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (zeroSent)
                    {
                        return PlanetDialogSkip;
                    }
                    zeroSent = true;
                    return "0";
                }, AppendEnter: true, MaxUses: 4),
                new(new Regex(@"\(Y/N\)|\[Y/N\]|clear|sure", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 3),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            // Done only once the Computer was opened, as with the silence setting: a Command prompt reprinted by a toll flood
            // before the Computer menu must not end the visit.
            prompt => computerOpened && IsMainCommandPromptText(prompt),
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Avoid] cleared all: {string.Join(" / ", lines.TakeLast(10))}\n");
        return lines;
    }

    /// <summary>
    /// One Computer visit that avoids several sectors: V and a sector for each, then Q. The Computer prompt comes back
    /// after each answer, and the next V goes only then.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetAvoidSectorsAsync(
        string agentId,
        IReadOnlyList<int> sectors,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        int[] pending = sectors.Where(sector => sector > 0).Distinct().ToArray();
        if (pending.Length == 0)
        {
            return [];
        }
        if (pending.Length == 1)
        {
            return await SetAvoidSectorAsync(agentId, pending[0], cancellationToken).ConfigureAwait(false);
        }

        EnsureAtCommandPromptFor("Setting avoided sectors");
        int asked = 0;      // V sent this many times
        int answered = 0;   // sector numbers sent
        bool computerQuitSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Avoid sectors",
            "C",
            false,
            [
                new(new Regex(@"Computer command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    // A reprint before the sector question was answered asks for nothing new.
                    if (asked > answered)
                    {
                        return PlanetDialogSkip;
                    }
                    if (asked < pending.Length)
                    {
                        asked++;
                        return "V";
                    }
                    if (!computerQuitSent)
                    {
                        computerQuitSent = true;
                        return "Q";
                    }
                    return PlanetDialogSkip;
                }, MaxUses: pending.Length * 3 + 6),
                new(new Regex(@"Which sector do you want to avoid", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (answered >= asked)
                    {
                        return PlanetDialogSkip;
                    }
                    return pending[answered++].ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: pending.Length * 2 + 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Avoid] {answered}/{pending.Length} sectors: {string.Join(" / ", lines.TakeLast(6))}" + "\n");
        return lines;
    }

    public async Task<IReadOnlyList<string>> SetAvoidSectorAsync(
        string agentId,
        int sector,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (sector < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(sector));
        }

        EnsureAtCommandPromptFor("Setting an avoided sector");
        bool avoidSent = false;
        bool computerOpened = false;
        bool computerQuitSent = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Avoid sector",
            "C",
            false,
            [
                new(new Regex(@"Computer command", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (!computerOpened)
                    {
                        computerOpened = true;
                        return "V";
                    }
                    // Leave once the answer is in, and only once: a reprint (a corp radio message mid-dialog, observed
                    // 2026-11-28 19:36) used to use up the quit and leave the HoloShip idle at the Computer prompt; a
                    // second Q would reach the main Command prompt (Quit).
                    if (avoidSent && !computerQuitSent)
                    {
                        computerQuitSent = true;
                        return "Q";
                    }
                    return PlanetDialogSkip;
                }, MaxUses: 8),
                new(new Regex(@"avoid|sector", RegexOptions.IgnoreCase), (_, _) =>
                {
                    if (avoidSent)
                    {
                        return PlanetDialogSkip;
                    }
                    avoidSent = true;
                    return sector.ToString(CultureInfo.InvariantCulture);
                }, AppendEnter: true, MaxUses: 2),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] lines = result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
        TWXProxy.Core.GlobalModules.DebugLog($"[Avoid] sector {sector}: {string.Join(" / ", lines.TakeLast(8))}\n");
        return lines;
    }

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>>> HoloScanAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Holographic scan");
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Holo scan",
            "S",
            false,
            [
                // Game X: "Select (H)olo Scan or (D)ensity Scan or (Q)uit? [D]" — "Holo" alone never matched "(H)olo",
                // so every scan backed out with Q (observed in every debug log since 2026-11-16).
                new(new Regex(@"\(H\)olo|Holo-?Scan or", RegexOptions.IgnoreCase), (_, _) => "H", MaxUses: 1),
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 6)
            ],
            IsMainCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        string[] texts = result.Lines.Select(line => line.Text).ToArray();
        var bySector = new Dictionary<int, IReadOnlyList<SectorAlien>>();
        for (int index = 0; index < texts.Length; index++)
        {
            Match header = SectorHeaderLine.Match(texts[index].Trim());
            if (header.Success)
            {
                int sector = int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture);
                bySector[sector] = ParseSectorAliensFrom(texts, index + 1);
            }
        }
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[Holo] {bySector.Count} sector(s): " + string.Join("; ", bySector.Select(entry =>
                $"{entry.Key}={string.Join(",", entry.Value.Select(alien => $"{alien.Race} {alien.Name} {alien.Fighters}"))}")) + "\n");
        return bySector;
    }

    /// <summary>
    /// A lone hunter's fighter surround (rin-surround.ts: "m{exit}* ... fZ{n}*zc o* &lt; ..." for each exit but StarDock and
    /// 1-10). Done one verified step at a time rather than as one burst: a move that meets fighters, a one-way warp, or a
    /// threat next door stops it with the ship where the game left it.
    /// </summary>
    public async Task<FighterSurroundResult> SurroundSectorAsync(
        string agentId,
        int sector,
        int fightersPerExit,
        int ourFighters,
        IReadOnlyCollection<int> excludedSectors,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (fightersPerExit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(fightersPerExit));
        }
        EnsureAtCommandPromptFor("A fighter surround");
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException("A fighter surround requires MTC action approval.");
        }
        // The warps come from this sector's own display, read before the holo scan prints its neighbours' headers.
        SectorAlienScan here = ReadSectorAliens(agentId);
        if (here.Sector != sector || here.Warps.Count == 0 || LatestCommandSector() != sector)
        {
            return FighterSurroundResult.Refused($"no fresh display of sector {sector} with its warps");
        }
        IReadOnlyDictionary<int, IReadOnlyList<SectorAlien>> holo = await HoloScanAsync(agentId, cancellationToken).ConfigureAwait(false);
        FighterSurroundPlan plan = FighterSurround.PlanExits(sector, here.Warps, holo, ourFighters, excludedSectors);
        if (plan.Threat is { } threat)
        {
            return FighterSurroundResult.Refused(
                $"{threat.Race} {threat.Name} with {threat.Fighters:N0} fighters next door in sector {plan.ThreatSector}");
        }
        if (plan.Exits.Count == 0)
        {
            return FighterSurroundResult.Refused("no exit to cover");
        }

        var covered = new List<int>();
        var lines = new List<string>();
        string? stopped = null;
        int carried = ourFighters;
        foreach (int exit in plan.Exits)
        {
            if (carried - fightersPerExit < 1)
            {
                stopped = "fighters ran low";
                break;
            }
            await MoveToSectorAsync(exit, cancellationToken).ConfigureAwait(false);
            if (LatestCommandSector() != exit)
            {
                stopped = $"the move to {exit} ended in sector {LatestCommandSector()?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}";
                break;
            }
            SectorAlienScan there = ReadSectorAliens(agentId);
            if (there.Sector == exit && there.Aliens.FirstOrDefault(alien => FighterSurround.IsThreat(alien, carried)) is { } arrived)
            {
                stopped = $"{arrived.Race} {arrived.Name} ({arrived.Fighters:N0} fighters) arrived in {exit}";
            }
            else if (there.Sector == exit && there.Warps.Count > 0 && !there.Warps.Contains(sector))
            {
                stopped = $"sector {exit} has no warp back to {sector}";
            }
            else
            {
                bool quantityAnswered = false;
                PlanetDialogResult drop = await RunPlanetDialogAsync(
                    "Surround fighter drop",
                    "F",
                    false,
                    [
                        new(new Regex(@"How many fighters do you want defending this sector", RegexOptions.IgnoreCase),
                            (_, _) =>
                            {
                                quantityAnswered = true;
                                return fightersPerExit.ToString(CultureInfo.InvariantCulture);
                            },
                            AppendEnter: true,
                            FromServerLine: true),
                        new(new Regex(@"\(C\)orporate|Corporate or Personal", RegexOptions.IgnoreCase), (_, _) => "C", FromServerLine: true),
                        // Offensive fighters attack whatever enters: the prey's way out.
                        new(new Regex(@"\(D\)efensive|Offensive or|\(T\)oll", RegexOptions.IgnoreCase), (_, _) => "O", FromServerLine: true)
                    ],
                    IsCommandPromptText,
                    cancellationToken).ConfigureAwait(false);
                string[] dropLines = drop.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
                lines.AddRange(dropLines);
                if (quantityAnswered && !FighterSurround.DeploymentRefused(dropLines))
                {
                    covered.Add(exit);
                    carried -= fightersPerExit;
                }
            }
            if (LatestCommandSector() == exit)
            {
                await MoveToSectorAsync(sector, cancellationToken).ConfigureAwait(false);
                if (LatestCommandSector() != sector)
                {
                    stopped = (stopped is null ? string.Empty : stopped + "; ") + $"could not return to {sector} from {exit}";
                    break;
                }
            }
            if (stopped is not null)
            {
                break;
            }
        }
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[Surround] sector {sector}: {covered.Count}/{plan.Exits.Count} exits covered ({string.Join(",", covered)}) with {fightersPerExit} each" +
            $"{(stopped is null ? string.Empty : $"; stopped: {stopped}")}.\n");
        return new FighterSurroundResult(covered, stopped, lines);
    }

    /// <summary>The sector in the newest Command prompt ("Command [TL=..]:[1234]"), or null when none shows one.</summary>
    private int? LatestCommandSector() =>
        GetRecentPromptObservations()
            .OrderByDescending(prompt => prompt.Timestamp)
            .Select(prompt => CommandSectorPrompt.Match(prompt.Text))
            .FirstOrDefault(match => match.Success) is { } match &&
        int.TryParse(match.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int current)
            ? current
            : null;

    private static List<SectorAlien> ParseSectorAliensFrom(string[] texts, int first)
    {
        var aliens = new List<SectorAlien>();
        string? label = null;
        for (int index = first; index < texts.Length; index++)
        {
            string raw = texts[index];
            string text = raw.Trim();
            if (text.StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Command [", StringComparison.OrdinalIgnoreCase) ||
                SectorHeaderLine.IsMatch(text))
            {
                break;
            }
            Match pilot = SectorPilotLine.Match(text);
            if (!pilot.Success)
            {
                int colon = text.IndexOf(':');
                if (colon > 0 && !text.StartsWith("in ", StringComparison.Ordinal))
                {
                    label = text[..colon].Trim();
                }
                continue;
            }
            if (pilot.Groups["label"].Success)
            {
                label = pilot.Groups["label"].Value.Trim();
            }
            else if (!raw.StartsWith("   ", StringComparison.Ordinal))
            {
                label = null;
            }
            if (label is null || NonAlienSectorLabels.Contains(label))
            {
                continue;
            }
            string pilotText = pilot.Groups["pilot"].Value.Trim();
            string rank = PilotRanks.FirstOrDefault(candidate =>
                pilotText.StartsWith(candidate + " ", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
            string name = rank.Length > 0 ? pilotText[rank.Length..].Trim() : pilotText;
            name = Regex.Replace(name, @"\s*\[\d+\]$", string.Empty);
            string? shipType = index + 1 < texts.Length &&
                AlienShipTypeLine.Match(texts[index + 1]) is { Success: true } typeMatch
                    ? typeMatch.Groups["type"].Value.Trim()
                    : null;
            aliens.Add(new SectorAlien(label, rank, name, ParseCombatNumber(pilot.Groups["fighters"].Value) ?? 0, shipType));
        }
        return aliens;
    }

    public SectorAlienScan ReadSectorAliens(string agentId)
    {
        ValidateAgentId(agentId);
        DateTimeOffset oldest = DateTimeOffset.UtcNow.AddMinutes(-2);
        MtcServerPrompt[] lines = (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= oldest)
            .ToArray();
        // Shots are reported even when no sector display is recent (observed: a Breen warped in during a long CIM
        // refresh and fired 33 waves while the scan, finding no sector header, reported nothing at all).
        DateTimeOffset? warningAt = lines
            .Where(line => line.Text.Contains("powering up weapons", StringComparison.OrdinalIgnoreCase) ||
                           line.Text.Contains("launches a wave of fighters at", StringComparison.OrdinalIgnoreCase) ||
                           line.Text.Contains("Shipboard Computers", StringComparison.OrdinalIgnoreCase) &&
                           line.Text.Contains(" destroyed ", StringComparison.OrdinalIgnoreCase))
            .Select(line => (DateTimeOffset?)line.Timestamp)
            .LastOrDefault();
        int start = Array.FindLastIndex(lines, line => SectorHeaderLine.IsMatch(line.Text.Trim()));
        if (start < 0)
        {
            return new SectorAlienScan(null, false, DateTimeOffset.MinValue, []) { WeaponsWarningAt = warningAt };
        }

        // A game-forced retreat after the last display ("You fled from Breen Loshu Shuathoj to sector 8343") makes that
        // display stale: report the new sector with no alien knowledge, so the flee reflex does not "escape" into the
        // sector the ship is already in (observed: "You are already in that sector!" while the Breen followed and fired).
        int fledIndex = Array.FindLastIndex(lines, line => FledToSectorLine.IsMatch(line.Text));
        if (fledIndex > start &&
            FledToSectorLine.Match(lines[fledIndex].Text) is { Success: true } fled &&
            int.TryParse(fled.Groups["sector"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int fledTo))
        {
            return new SectorAlienScan(fledTo, false, lines[fledIndex].Timestamp, []) { WeaponsWarningAt = warningAt };
        }

        Match header = SectorHeaderLine.Match(lines[start].Text.Trim());
        int sector = int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture);
        bool federation = header.Groups["region"].Value.Contains("Federation", StringComparison.OrdinalIgnoreCase);
        var aliens = new List<SectorAlien>();
        var rivals = new List<SectorRival>();
        string? label = null;
        for (int index = start + 1; index < lines.Length; index++)
        {
            string raw = lines[index].Text;
            string text = raw.Trim();
            if (text.StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Command [", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            Match pilot = SectorPilotLine.Match(text);
            if (!pilot.Success)
            {
                // A labelled line of another kind (Ports, Planets, ...) ends the previous label's continuation.
                int colon = text.IndexOf(':');
                if (colon > 0 && !text.StartsWith("in ", StringComparison.Ordinal))
                {
                    label = text[..colon].Trim();
                }
                continue;
            }
            if (pilot.Groups["label"].Success)
            {
                label = pilot.Groups["label"].Value.Trim();
            }
            else if (!raw.StartsWith("   ", StringComparison.Ordinal))
            {
                label = null;
            }
            if (string.Equals(label, "Traders", StringComparison.OrdinalIgnoreCase))
            {
                string traderText = pilot.Groups["pilot"].Value.Trim();
                int? corpTag = Regex.Match(traderText, @"\[(?<n>\d+)\]\s*$") is { Success: true } tag
                    ? ParseCombatNumber(tag.Groups["n"].Value)
                    : null;
                string traderName = Regex.Replace(traderText, @"\s*\[\d+\]\s*$", string.Empty);
                string? traderShip = index + 1 < lines.Length &&
                    AlienShipTypeLine.Match(lines[index + 1].Text) is { Success: true } traderShipMatch
                        ? traderShipMatch.Groups["type"].Value.Trim()
                        : null;
                rivals.Add(new SectorRival(traderName, corpTag, ParseCombatNumber(pilot.Groups["fighters"].Value) ?? 0, traderShip));
                continue;
            }
            if (label is null || NonAlienSectorLabels.Contains(label))
            {
                continue;
            }
            string pilotText = pilot.Groups["pilot"].Value.Trim();
            string rank = PilotRanks.FirstOrDefault(candidate =>
                pilotText.StartsWith(candidate + " ", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
            string name = rank.Length > 0 ? pilotText[rank.Length..].Trim() : pilotText;
            name = Regex.Replace(name, @"\s*\[\d+\]$", string.Empty);
            string? shipType = index + 1 < lines.Length &&
                AlienShipTypeLine.Match(lines[index + 1].Text) is { Success: true } typeMatch
                    ? typeMatch.Groups["type"].Value.Trim()
                    : null;
            aliens.Add(new SectorAlien(label, rank, name, ParseCombatNumber(pilot.Groups["fighters"].Value) ?? 0, shipType));
        }

        int[] warps = lines.Skip(start + 1)
            .Select(line => line.Text.Trim())
            .FirstOrDefault(text => text.StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase)) is { } warpText
                ? Regex.Matches(warpText[(warpText.IndexOf(':') + 1)..], @"\d+")
                    .Select(match => int.Parse(match.Value, CultureInfo.InvariantCulture))
                    .ToArray()
                : [];
        SectorRivalGuard? rivalGuard = null;
        var planetNames = new List<string>();
        bool inPlanetList = false;
        foreach (MtcServerPrompt displayLine in lines.Skip(start + 1))
        {
            string shown = displayLine.Text;
            if (shown.TrimStart().StartsWith("Warps to Sector", StringComparison.OrdinalIgnoreCase) ||
                shown.TrimStart().StartsWith("Command [", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if (RivalFightersLine.Match(shown) is { Success: true } guard &&
                !guard.Groups["who"].Value.Contains("your", StringComparison.OrdinalIgnoreCase) &&
                !guard.Groups["who"].Value.Contains("Ferrengi", StringComparison.OrdinalIgnoreCase) &&
                !Regex.IsMatch(guard.Groups["who"].Value, @"\baliens?\b", RegexOptions.IgnoreCase))
            {
                rivalGuard = new SectorRivalGuard(
                    ParseCombatNumber(guard.Groups["n"].Value) ?? 0,
                    Regex.Replace(guard.Groups["who"].Value, @"^\s*belong(?:s)? to\s+", string.Empty, RegexOptions.IgnoreCase).Trim(),
                    guard.Groups["mode"].Success ? guard.Groups["mode"].Value.Trim() : null);
            }
            if (shown.TrimStart().StartsWith("Planets", StringComparison.OrdinalIgnoreCase))
            {
                inPlanetList = true;
            }
            else if (!shown.StartsWith(' '))
            {
                inPlanetList = false;
            }
            if (inPlanetList && SectorPlanetEntry.Match(shown) is { Success: true } planetEntry)
            {
                planetNames.Add(planetEntry.Groups["name"].Value.Trim());
            }
        }
        return new SectorAlienScan(sector, federation, lines[start].Timestamp, aliens)
        {
            RivalGuard = rivalGuard,
            PlanetNames = planetNames,
            Warps = warps,
            Rivals = rivals,
            WeaponsWarningAt = warningAt
        };
    }

    public async Task<CombatRoundResult> AttackAlienAsync(
        string agentId,
        int fighters,
        CancellationToken cancellationToken = default,
        string? targetName = null,
        int? expectedEnemyFighters = null)
    {
        ValidateAgentId(agentId);
        if (fighters < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(fighters));
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        MtcServerPrompt? latest = GetRecentPromptObservations()
            .Where(prompt => prompt.Timestamp <= now && !prompt.IsPresenceHeartbeat)
            .OrderByDescending(prompt => prompt.Timestamp)
            .FirstOrDefault();
        bool fromCombatPrompt =
            latest is not null &&
            TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(latest.Text, out string latestSurface) &&
            latestSurface.Equals("CombatAction", StringComparison.OrdinalIgnoreCase);
        if (!fromCombatPrompt)
        {
            EnsureAtCommandPromptFor("Attacking an alien");
        }

        int sent = 0;
        int? maximumWave = null;
        bool waveSent = false;
        bool attackedAlien = false;
        int? theirsAtPrompt = null;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Alien attack",
            "A",
            false,
            [
                new(CombatWavePrompt,
                    (match, _) =>
                    {
                        maximumWave = ParseCombatNumber(match.Groups["max"].Value);
                        sent = Math.Clamp(
                            CombatWaveSizing.ScaleToShownFighters(fighters, expectedEnemyFighters, theirsAtPrompt),
                            0, maximumWave ?? fighters);
                        if (targetName is { Length: > 0 } && theirsAtPrompt == 0)
                        {
                            // The target has spent every fighter (observed "Attack Dafo Xuoqez's Scout (55,000-0)"):
                            // only its force-shield remains, so probe instead of obliterating it.
                            sent = Math.Min(sent, ZeroFighterProbe);
                        }
                        waveSent = true;
                        return sent.ToString(CultureInfo.InvariantCulture);
                    },
                    AppendEnter: true),
                // The server draws the combat prompt in pieces ("Choose your action, Captain : (" then the full line);
                // the A this dialog sent answers it, so a redraw seen before the wave prompt is skipped.
                new(new Regex(@"Choose your action, Captain", RegexOptions.IgnoreCase),
                    (_, _) => waveSent ? null : PlanetDialogSkip,
                    MaxUses: 3),
                // From the Command prompt the game offers each ship in turn; only an alien target is accepted.
                new(AttackTargetPrompt,
                    (match, _) =>
                    {
                        // A named target (an alien pilot read from the sector display) is matched by name only.
                        // Titles we do not know ("Merchant Prince Montor") stay in the parsed name while the prompt
                        // says "Attack Montor's Ruby Dagger": fall back to the name's last word.
                        bool alien = targetName is { Length: > 0 }
                            ? match.Value.Contains(targetName + "'s", StringComparison.OrdinalIgnoreCase) ||
                              match.Value.Contains(targetName.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1] + "'s", StringComparison.OrdinalIgnoreCase)
                            : match.Value.Contains("Ferrengi", StringComparison.OrdinalIgnoreCase) ||
                              match.Value.Contains("Alien", StringComparison.OrdinalIgnoreCase);
                        attackedAlien |= alien;
                        if (alien && AttackOddsPattern.Match(match.Value) is { Success: true } odds)
                        {
                            theirsAtPrompt = ParseCombatNumber(odds.Groups["theirs"].Value);
                        }
                        return alien ? "Y" : "N";
                    },
                    MaxUses: 10)
            ],
            prompt =>
                waveSent &&
                TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string surface) &&
                (surface.Equals("Command", StringComparison.OrdinalIgnoreCase) ||
                 surface.Equals("CombatAction", StringComparison.OrdinalIgnoreCase)) ||
                !waveSent && !fromCombatPrompt && IsCommandPromptText(prompt),
            cancellationToken).ConfigureAwait(false);

        if (!waveSent)
        {
            throw new InvalidOperationException(
                attackedAlien ? "The attack ended before a wave could be sent." : "No alien target was offered; nothing was attacked.");
        }

        string[] lines = result.Lines.Select(line => line.Text).ToArray();
        int? Find(Regex regex, string group) =>
            lines.Select(text => regex.Match(text)).Where(match => match.Success)
                .Select(match => ParseCombatNumber(match.Groups[group].Value)).LastOrDefault();
        // Game X reports a kill in two parts ("For attacking this slimeball ... +2659 alignment" then "For defeating
        // this villain ... +1031"), so experience and alignment are summed over the round.
        int alignmentChange = lines.Select(text => CombatAlignmentLine.Match(text)).Where(match => match.Success)
            .Sum(match => (ParseCombatNumber(match.Groups["n"].Value) ?? 0) * (match.Groups["dir"].Value == "up" ? 1 : -1));
        int experienceGained = lines.Select(text => CombatExperienceLine.Match(text)).Where(match => match.Success)
            .Sum(match => ParseCombatNumber(match.Groups["exp"].Value) ?? 0);
        int loot = (Find(CombatBountyLine, "credits") ?? 0) + (Find(CombatLootLine, "credits") ?? 0);
        bool stillInCombat =
            TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(result.FinalPrompt.Text, out string finalSurface) &&
            finalSurface.Equals("CombatAction", StringComparison.OrdinalIgnoreCase);
        var round = new CombatRoundResult(
            Find(CombatShieldLine, "pct"),
            sent,
            maximumWave,
            Find(CombatLostLine, "lost"),
            Find(CombatLostLine, "left"),
            Find(CombatKilledLine, "killed"),
            Find(CombatKilledLine, "left") ?? (theirsAtPrompt == 0 ? 0 : null),
            loot,
            experienceGained,
            alignmentChange,
            LLMSurvivingProxyAgent.Core.CombatText.TargetWarpedOut(lines, targetName),
            LLMSurvivingProxyAgent.Core.CombatText.EnemyDestroyed(lines),
            LLMSurvivingProxyAgent.Core.CombatText.Captured(lines),
            stillInCombat,
            lines.Select(text => text.Trim()).Where(text => text.Length > 0).TakeLast(30).ToArray());
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[Combat] sent={sent} max={maximumWave} shields={round.ShieldPercentBefore}% lost={round.FightersLost} killed={round.EnemyFightersKilled} left={round.EnemyFightersRemaining} bounty={round.BountyCredits} exp={round.ExperienceGained} align={round.AlignmentChange} warped={round.EnemyWarpedOut} destroyed={round.EnemyDestroyed} captured={round.Captured} inCombat={stillInCombat}.\n");
        return round;
    }
}
