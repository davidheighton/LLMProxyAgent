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
    Func<string, Task<MtcRpcActionResult>>? stopScriptByName = null,
    Func<IReadOnlyList<MtcServerPrompt>>? getRecentServerLines = null,
    Func<GameScriptInputPrompt?>? getCurrentScriptInputPrompt = null,
    Action<bool>? setNativeHaggleEnabled = null,
    Func<GameScriptInputPrompt, string, Task<MtcRpcActionResult>>? submitScriptInput = null) :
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
            MtcServerPrompt? stalled = GetRecentPromptObservations()
                .OrderByDescending(prompt => prompt.Timestamp)
                .FirstOrDefault();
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
        bool tollOffered = GetRecentPromptObservations()
            .Concat(getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= tollWindowStart)
            .Any(line =>
                line.Text.Contains(",P,S,", StringComparison.OrdinalIgnoreCase) ||
                line.Text.Contains("[Toll]", StringComparison.OrdinalIgnoreCase) ||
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
        string choice = attack ? "A" : tollOffered ? "P" : "R";
        int attackWave = attack ? Math.Min(ourFighters!.Value - 1000, alienGuards!.Value * 3 + 50) : 0;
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
            !string.Equals(surface, "WarpConfirmation", StringComparison.OrdinalIgnoreCase))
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
                string.Equals(promptSurface, "StopInSector", StringComparison.OrdinalIgnoreCase))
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
            string answerText = prompt[quantityMatch.Length..].Trim();
            if (int.TryParse(
                    answerText.Replace(",", string.Empty, StringComparison.Ordinal),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int answer) &&
                answeredQuantityPrompts.Contains((product, isSale, maximum, answer)))
            {
                return true;
            }
        }

        Match offerMatch = PortTradeOfferPrompt.Match(prompt);
        if (!offerMatch.Success)
        {
            return false;
        }

        string submittedOfferText = prompt[offerMatch.Length..].Trim();
        return long.TryParse(
                submittedOfferText.Replace(",", string.Empty, StringComparison.Ordinal),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out long submittedOffer) &&
            answeredOfferPrices.Contains(submittedOffer);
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

        MtcRpcActionResult result = await runWorldTradeScript(WorldTradeScriptReference)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"MTC rejected TWX World Trade mode: {result.Message}");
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
        if (!isAtCommandPrompt())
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

        await RunCimScriptAsync("utilities/MTC_WarpCIM.ts", cancellationToken).ConfigureAwait(false);
    }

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

    private static readonly TimeSpan PlanetDialogTimeout = TimeSpan.FromSeconds(25);

    /// <summary>A step response meaning "seen; send nothing and keep waiting".</summary>
    private const string PlanetDialogSkip = "\u0000skip";

    private sealed record PlanetDialogStep(
        Regex Prompt,
        Func<Match, int, string?> Respond,
        bool AppendEnter = false,
        int MaxUses = 1,
        bool FromServerLine = false);

    private sealed class PlanetDialogResult(IReadOnlyList<MtcServerPrompt> lines, MtcServerPrompt finalPrompt)
    {
        public IReadOnlyList<MtcServerPrompt> Lines { get; } = lines;
        public MtcServerPrompt FinalPrompt { get; } = finalPrompt;
    }

    /// <summary>A prompt waiting for input ends with ?, :, ], or ); an echoed answer or a partial line does not.</summary>
    private static bool IsAwaitingInput(string text)
    {
        string trimmed = text.TrimEnd();
        return trimmed.Length > 0 && trimmed[^1] is '?' or ':' or ']' or ')';
    }

    private async Task<PlanetDialogResult> RunPlanetDialogAsync(
        string description,
        string initialKeys,
        bool initialEnter,
        IReadOnlyList<PlanetDialogStep> steps,
        Func<MtcServerPrompt, bool> isFinished,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _commandsApproved) == 0)
        {
            throw new UnauthorizedAccessException($"{description} requires MTC action approval.");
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
        DateTimeOffset deadline = startedAt + PlanetDialogTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Some questions arrive as plain lines followed by an input box ("What do you want to name this
            // planet? (Class M, Earth Type)" then "[-----]"); steps marked FromServerLine answer those too.
            MtcServerPrompt? prompt = GetRecentPromptObservations()
                .Where(candidate =>
                    !candidate.IsPresenceHeartbeat &&
                    candidate.Timestamp > lastHandled &&
                    IsAwaitingInput(candidate.Text))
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
            if (isFinished(prompt))
            {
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
                TWXProxy.Core.GlobalModules.DebugLog(
                    $"[Planet] {description}: '{Shorten(prompt.Text)}' -> '{response}'{(step.AppendEnter ? " + Enter" : string.Empty)}.\n");
                MtcRpcActionResult reply = await submitCommand(response, step.AppendEnter)
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!reply.Success)
                {
                    throw new InvalidOperationException($"MTC rejected a {description} reply: {reply.Message}");
                }

                answered = true;
            }

            if (!answered)
            {
                // Never leave the session parked in a submenu: when the prompt offers a quit key, back out first.
                bool backedOut = false;
                if (QuitOptionOffered.IsMatch(prompt.Text))
                {
                    MtcRpcActionResult quit = await submitCommand("Q", false)
                        .WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                    backedOut = quit.Success;
                }
                TWXProxy.Core.GlobalModules.DebugLog(
                    $"[Planet] {description}: unrecognized prompt '{Shorten(prompt.Text)}'; {(backedOut ? "backed out with Q" : "nothing sent")}.\n");
                throw new InvalidDataException(
                    $"{description} stopped at an unrecognized prompt: '{Shorten(prompt.Text)}'. No response was sent.");
            }
        }

        throw new TimeoutException($"{description} did not finish within {PlanetDialogTimeout.TotalSeconds:N0} seconds.");

        static string Shorten(string text) => text.Length <= 120 ? text.Trim() : text.Trim()[..120];
    }

    private static bool IsCommandPromptText(MtcServerPrompt prompt) =>
        TradeWarsTelnetTelemetryDecoder.TryGetPromptSurface(prompt.Text, out string surface) &&
        string.Equals(surface, "Command", StringComparison.OrdinalIgnoreCase);

    private static readonly Regex PlanetCommandPrompt =
        new(@"Planet command \(\?=help\) \[[A-Z]\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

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
                    MaxUses: 2),
                // Inside the area: list its options once with "?", then leave without choosing anything.
                new(new Regex(@".", RegexOptions.Singleline),
                    (_, use) => !areaOpened ? null : use == 0 ? "?" : "Q",
                    MaxUses: 4)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    private static readonly Regex SectorDisplayHeader = new(@"^\s*Sector\s*:\s*(?<sector>\d+)\b", RegexOptions.Compiled);
    private static readonly Regex SectorPlanetEntry = new(@"\((?<letter>[A-Z])\)\s+(?<name>.+?)\s*$", RegexOptions.Compiled);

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
                    MaxUses: 2),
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

    public async Task<IReadOnlyList<string>> BuyShipWithoutTradeInAsync(
        string agentId,
        string shipType,
        string shipName,
        CancellationToken cancellationToken = default)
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
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase),
                    (_, use) => use == 0 ? "S" : "Q",
                    MaxUses: 2),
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
                // Keep the current ship (and everything aboard it) instead of trading it in.
                new(new Regex(@"trade in", RegexOptions.IgnoreCase), (_, _) => "N", MaxUses: 1),
                // Without a trade-in: "Oh! Big spender eh? ... You ready to deal?"
                new(new Regex(@"You ready to deal\?", RegexOptions.IgnoreCase), (_, _) => "Y"),
                new(new Regex(@"Which ship are you interested in", RegexOptions.IgnoreCase),
                    (_, use) => FindShipLetter() is { } letter ? letter : use == 0 ? "?" : null,
                    MaxUses: 3),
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
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<string>> TowOwnedShipAsync(
        string agentId,
        string shipNameOrType,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Towing a ship");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Tow control",
            "W",
            false,
            [
                new(new Regex(@"tow a manned ship", RegexOptions.IgnoreCase), (_, _) => "N"),
                // "Available Ships in Sector" rows: "   4   551 Imperial Meridi Corp   0   0   0  Imperial StarShip".
                new(new Regex(@"Choose which ship to tow|Which ship do you want to tow", RegexOptions.IgnoreCase),
                    (_, _) => FindOwnedShipNumber(startedAt, shipNameOrType),
                    AppendEnter: true)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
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
        if (lines.Any(text => text.Contains("not have enough Fuel Ore", StringComparison.OrdinalIgnoreCase)))
        {
            return TransWarpOutcome.NotEnoughFuel;
        }
        if (lines.Any(text => text.Contains("No locating beam found", StringComparison.OrdinalIgnoreCase)))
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

    public async Task<int> BuyFuelOreAsync(
        string agentId,
        int quantity,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Buying Fuel Ore");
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

    private static readonly Regex QuitOptionOffered =
        new(@"[(,]\s*Q\s*[,)=]|<Q\b|\[Q\]|\bQ to |Q=Quit", RegexOptions.Compiled);

    private static readonly Regex SectorShipRow =
        new(@"^\s*(?<number>\d+)\s+(?<sector>\d+)\s+(?<rest>.+?)\s*$", RegexOptions.Compiled);

    private string? FindOwnedShipNumber(DateTimeOffset since, string shipNameOrType) =>
        (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= since)
            .Select(line => SectorShipRow.Match(line.Text))
            .LastOrDefault(match => match.Success &&
                match.Groups["rest"].Value.Contains(shipNameOrType, StringComparison.OrdinalIgnoreCase))
            ?.Groups["number"].Value;

    // Transporter rows: "Ship  Sect Name  Fighters Shields Hops Type"; only a ship 0 hops away (this sector) is boarded,
    // so a ship left behind (a tow that dropped on reconnect) is never boarded from across the map by mistake.
    private static readonly Regex TransporterRow =
        new(@"^\s*(?<number>\d+)\s+(?<sector>\d+)\s+.+?\s(?<hops>\d+)\s+(?<type>[A-Za-z' ]+?)\s*$", RegexOptions.Compiled);

    private string? FindOwnedShipNumberHere(DateTimeOffset since, string shipNameOrType) =>
        (getRecentServerLines?.Invoke() ?? [])
            .Where(line => line.Timestamp >= since)
            .Select(line => (line.Text, Match: TransporterRow.Match(line.Text)))
            .LastOrDefault(row => row.Match.Success &&
                row.Match.Groups["hops"].Value == "0" &&
                row.Text.Contains(shipNameOrType, StringComparison.OrdinalIgnoreCase))
            .Match?.Groups["number"].Value;

    public async Task<IReadOnlyList<string>> TransportToShipAsync(
        string agentId,
        string shipNameOrType,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        EnsureAtCommandPromptFor("Transporting to another ship");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Ship transport",
            "X",
            false,
            [
                // The transporter lists ships again after a beam; the second time, exit it.
                new(new Regex(@"(?:Choose|Which) ship|ship .*transport|transport .*ship|beam", RegexOptions.IgnoreCase),
                    (_, use) => use == 0 ? FindOwnedShipNumberHere(startedAt, shipNameOrType) ?? "Q" : "Q",
                    AppendEnter: true,
                    MaxUses: 2),
                new(new Regex(@"\(Y/N\)|\[Y/N\]", RegexOptions.IgnoreCase), (_, _) => "Y", MaxUses: 2),
                new(new Regex(@"password", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true),
                // The FedSpace repossession warning ends in a pause.
                new(new Regex(@"\[Pause\]", RegexOptions.IgnoreCase), (_, _) => string.Empty, AppendEnter: true, MaxUses: 3)
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
        return result.Lines.Select(line => line.Text.TrimEnd()).Where(text => text.Length > 0).ToArray();
    }

    public async Task<IReadOnlyList<string>> BuyEmporiumEquipmentAsync(
        string agentId,
        char itemKey,
        CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        if (itemKey is not ('R' or 'F' or 'Y' or 'W'))
        {
            throw new ArgumentOutOfRangeException(nameof(itemKey));
        }

        EnsureAtCommandPromptFor("A Hardware Emporium purchase");
        bool emporiumVisited = false;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Emporium item {itemKey} purchase",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "S"),
                new(new Regex(@"<StarDock> Where to\?", RegexOptions.IgnoreCase),
                    (_, use) => use == 0 ? "H" : "Q",
                    MaxUses: 2),
                new(new Regex(@"<Hardware Emporium> So what are you looking for", RegexOptions.IgnoreCase),
                    (_, _) =>
                    {
                        if (!emporiumVisited)
                        {
                            emporiumVisited = true;
                            return itemKey.ToString();
                        }
                        return "Q";
                    },
                    MaxUses: 2),
                // Long-range scanners: always the Holographic one.
                new(new Regex(@"Which would you like\? \(H/D/Quit\)", RegexOptions.IgnoreCase), (_, _) => "H"),
                // TransWarp drives: Type 2 jumps with a ship in tow.
                new(new Regex(@"Which would you like\? \(1/2/U/Quit\)", RegexOptions.IgnoreCase), (_, _) => "2"),
                new(new Regex(@"interested\?|\(Y/N\)", RegexOptions.IgnoreCase), (_, _) => "Y")
            ],
            IsCommandPromptText,
            cancellationToken).ConfigureAwait(false);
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
        var lines = new List<string>();
        PlanetDialogResult sold = await RunPlanetDialogAsync(
            "Selling cargo for colonist room",
            "P",
            false,
            [
                new(new Regex(@"Enter your choice \[[A-Z]\] \?", RegexOptions.IgnoreCase), (_, _) => "T"),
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
                [new(new Regex(@"jettison all cargo", RegexOptions.IgnoreCase), (_, _) => "Y")],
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
                    (_, _) => emporiumVisited ? "Q" : "H", MaxUses: 2),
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
                line.Text.Contains("not allowed", StringComparison.OrdinalIgnoreCase)))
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
        foreach (MtcServerPrompt line in lines.Reverse())
        {
            Match match = PlanetListingLine.Match(line.Text);
            if (match.Success &&
                match.Groups["name"].Value.Trim().StartsWith(planetName, StringComparison.OrdinalIgnoreCase))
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
        EnsureAtCommandPromptFor("Landing on a planet");
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        PlanetDialogResult result = await RunPlanetDialogAsync(
            $"Landing on {planetName}",
            "L",
            false,
            [
                new(new Regex(@"Land on which planet", RegexOptions.IgnoreCase),
                    (_, _) => FindPlanetNumber(
                            (getRecentServerLines?.Invoke() ?? []).Where(line => line.Timestamp >= startedAt),
                            planetName) is { } number
                        ? number.ToString(CultureInfo.InvariantCulture)
                        : null,
                    AppendEnter: true)
            ],
            prompt => PlanetCommandPrompt.IsMatch(prompt.Text),
            cancellationToken).ConfigureAwait(false);
        return ParsePlanetReport(result.Lines)
            ?? throw new InvalidDataException($"Landed on {planetName}, but its planet display could not be read.");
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
                ParseCount(row.Groups["maximum"].Value) ?? 0));
        }

        return new PlanetReport(
            int.Parse(header.Groups["number"].Value, CultureInfo.InvariantCulture),
            int.Parse(header.Groups["sector"].Value, CultureInfo.InvariantCulture),
            header.Groups["name"].Value,
            classLetter,
            className,
            rows);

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
                    new(PlanetCommandPrompt, (_, _) => "Q", MaxUses: 2),
                    new(new Regex(@"Planetary Attack Command", RegexOptions.IgnoreCase), (_, _) => "Q")
                ],
                IsCommandPromptText,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DestroyLandedPlanetAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ValidateAgentId(agentId);
        PlanetDialogResult result = await RunPlanetDialogAsync(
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
        if (!result.Lines.Any(line =>
                line.Text.Contains("blowing up this planet", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("The planet destruction was not confirmed by the server.");
        }
    }

    public async Task<int> TakeColonistsAtTerraAsync(string agentId, CancellationToken cancellationToken = default)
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
                new(new Regex(@"\(L\)eave or \(T\)ake Colonists", RegexOptions.IgnoreCase), (_, _) => "T"),
                new(new Regex(@"How many groups of Colonists do you want to take \(\[(?<holds>\d+)\]", RegexOptions.IgnoreCase),
                    (match, _) =>
                    {
                        taken = int.Parse(match.Groups["holds"].Value, CultureInfo.InvariantCulture);
                        return string.Empty;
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
    private static readonly Regex CombatExperienceLine =
        new(@"you receive\s*(?<exp>[\d,]+)\s*experience point", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CombatAlignmentLine =
        new(@"alignment went (?<dir>up|down) by\s*(?<n>[\d,]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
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

    public async Task<CombatRoundResult> AttackAlienAsync(
        string agentId,
        int fighters,
        CancellationToken cancellationToken = default)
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
        PlanetDialogResult result = await RunPlanetDialogAsync(
            "Alien attack",
            "A",
            false,
            [
                new(CombatWavePrompt,
                    (match, _) =>
                    {
                        maximumWave = ParseCombatNumber(match.Groups["max"].Value);
                        sent = Math.Clamp(fighters, 0, maximumWave ?? fighters);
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
                        bool alien = match.Value.Contains("Ferrengi", StringComparison.OrdinalIgnoreCase) ||
                                     match.Value.Contains("Alien", StringComparison.OrdinalIgnoreCase);
                        attackedAlien |= alien;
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
        Match? alignment = lines.Select(text => CombatAlignmentLine.Match(text)).LastOrDefault(match => match.Success);
        int alignmentChange = alignment is null
            ? 0
            : (ParseCombatNumber(alignment.Groups["n"].Value) ?? 0) * (alignment.Groups["dir"].Value == "up" ? 1 : -1);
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
            Find(CombatKilledLine, "left"),
            Find(CombatBountyLine, "credits") ?? 0,
            Find(CombatExperienceLine, "exp") ?? 0,
            alignmentChange,
            lines.Any(text => text.Contains("warps out of the sector", StringComparison.OrdinalIgnoreCase)),
            lines.Any(text => text.Contains("destroyed the", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("ship explodes", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("blown up", StringComparison.OrdinalIgnoreCase)),
            lines.Any(text => text.Contains("captur", StringComparison.OrdinalIgnoreCase)),
            stillInCombat,
            lines.Select(text => text.Trim()).Where(text => text.Length > 0).TakeLast(30).ToArray());
        TWXProxy.Core.GlobalModules.DebugLog(
            $"[Combat] sent={sent} max={maximumWave} shields={round.ShieldPercentBefore}% lost={round.FightersLost} killed={round.EnemyFightersKilled} left={round.EnemyFightersRemaining} bounty={round.BountyCredits} exp={round.ExperienceGained} align={round.AlignmentChange} warped={round.EnemyWarpedOut} destroyed={round.EnemyDestroyed} captured={round.Captured} inCombat={stillInCombat}.\n");
        return round;
    }
}
