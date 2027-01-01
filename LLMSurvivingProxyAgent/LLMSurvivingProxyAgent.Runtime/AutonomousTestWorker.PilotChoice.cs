using System.Globalization;
using LLMSurvivingProxyAgent.Core;
using Microsoft.Extensions.Logging;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// The pilot chooses its ship's next work (<see cref="PilotMenu"/>). The call runs in the background; the choice ends the wait of the routine it
/// names and moves it forward in the rule order. The routine still checks everything it always checks, and safety rules stay first.
/// </summary>
public sealed partial class AutonomousTestWorker
{
    private Task<PilotChoice>? _pilotChoiceTask;
    private DateTimeOffset _nextPilotChoiceAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(2);
    private readonly Dictionary<string, DateTimeOffset> _pilotChoseAt = new(StringComparer.Ordinal);
    private readonly Queue<(string What, DateTimeOffset At)> _pilotLately = new();
    private DateTimeOffset _pilotBanksUntil;
    private bool _homeGoodsShort;
    private bool _sellOffFoundNothing;
    private bool _planetTradeFoundNothing;
    private PlanetProduct? _pilotFarm;
    private DateTimeOffset _pilotFarmUntil;

    /// <summary>The products the home citadels were refused for when the CEO last asked.</summary>
    private IReadOnlySet<PlanetProduct> HomeAsksFor =>
        new[] { PlanetProduct.FuelOre, PlanetProduct.Organics, PlanetProduct.Equipment }.Where(product => AskedOf(_homeGoodsAsked, product) > 0).ToHashSet();

    private bool AllHomeCitadelsBuild => _homeCitadelPlanets.Count > 0 &&
        _homeCitadelPlanets.All(citadel => citadel.Level >= 6 || _planetSurvey.TryGetValue(citadel.Name, out var seen) && seen.Report.Building);

    private DateTimeOffset _pilotFetchesColonistsUntil;

    /// <summary>The CEO's pilot sent it for colonists; the home farms only, and not once the ships are called home.</summary>
    private bool PilotFetchesColonists => DateTimeOffset.UtcNow < _pilotFetchesColonistsUntil && AwayFarmSector is null && !CalledHome;

    private long DailyOf(PlanetProduct farm) => _planetFarm.RoleLastOutput.TryGetValue(farm, out var last) ? last.Daily : 0;

    private long HomeDaily(PlanetProduct farm) => Math.Max(DailyOf(farm), HomeDailyOf(_homeGoodsAsked, farm));

    private IReadOnlyList<PlanetProduct> FarmsWorthLoads =>
        PilotMenu.FarmsWorthLoads(_planetFarm.Roles.Keys.Select(farm => (farm, AskedOf(_homeGoodsAsked, farm), HomeDaily(farm))));

    private PlanetProduct? PilotsFarm => DateTimeOffset.UtcNow < _pilotFarmUntil ? _pilotFarm : null;

    /// <summary>
    /// The farms that still grow, when there are two or more and no citadel waits for the colonists: that one takes every load.
    /// Only while the home citadels ask for some farm's goods, or nothing tells the farms apart: corp-d's pilot, before anyone had looked, read
    /// "Nobody needs more" of all three and bound twenty minutes of loads to the first (2026-12-27 22:19).
    /// </summary>
    private IEnumerable<PilotMenuEntry> FarmsToChoose()
    {
        // One that nobody needs is no choice: told "Nobody needs more FuelOre now", corp-c's pilot took that farm for its 20 minutes (2026-12-27 23:05).
        PlanetProduct[] growing = FarmsWorthLoads.Where(farm => !_planetFarm.RoleSaturated.Contains(farm)).ToArray();
        if (_myRole != RoleColonizer || growing.Length < 2 || CitadelForMyColonists is not null || DateTimeOffset.UtcNow < _pilotFarmUntil)
        {
            return [];
        }
        return growing.Select(farm => new PilotMenuEntry(PilotMenu.Farm(farm), PilotMenu.FarmFacts(farm, _planetFarm.Roles[farm],
            _planetFarm.RoleColonists.GetValueOrDefault(farm), DailyOf(farm),
            AskedOf(_homeGoodsAsked, farm), HomeDaily(farm))));
    }

    /// <summary>
    /// The small model that talks and chooses: the reactive brain, which had nothing to do but name new characters. The pilot's own qwen3:0.6b
    /// chose from a menu no better than chance and parrots its instructions on the radio (trial of 2026-12-27).
    /// </summary>
    private ModelConfiguration? SmallBrain() =>
        string.IsNullOrWhiteSpace(_identityModelName) ? null
        : (identityModelTemplate ?? new ModelConfiguration(LlmBackends.Ollama, _identityModelName, modelEndpoint)) with { Model = _identityModelName } is var brain &&
          LlmBackends.IsSupported(brain.Provider) ? brain : null;

    /// <summary>Whether the pilot ordered a deposit that is still worth the visit.</summary>
    private bool PilotBanks(long credits, long keep) =>
        DateTimeOffset.UtcNow < _pilotBanksUntil && credits >= keep + PilotMenu.SmallestDeposit;

    private IReadOnlyList<PilotMenuEntry> BuildPilotMenu(string currentAgentId, AutonomousTestSessionState sessionState, GameSituationReport situation)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!allowGameActions || string.IsNullOrWhiteSpace(teamId) || _myRole is null || !_team.CaughtUp || CalledHome ||
            sessionState.Travel is not null || _planetFarm.ColonistsAboard > 0 && _myRole != RoleColonizer ||
            situation.Snapshot is not { SynchronizedCredits: { } credits, CurrentSector: { } sector } snapshot ||
            GameplayRewardCalculator.IsEscapePod(snapshot) || !IsCommandPromptEligible(situation) ||
            (_team.HomeSector ?? _home?.HomeSector) is not { } home)
        {
            return [];
        }
        var possible = new List<PilotMenuEntry>();
        var due = new HashSet<string>(StringComparer.Ordinal);
        string Otherwise(string job, DateTimeOffset until)
        {
            if (PilotMenu.Waits(until, now))
            {
                return $"Otherwise you wait {Minutes(until)}.";
            }
            due.Add(job);
            return "It is due now.";
        }
        string Minutes(DateTimeOffset until) => $"{Math.Ceiling((until - now).TotalMinutes):0} more minutes";
        bool atHome = sector == home;
        bool worksCitadels = RoleAllows(CorpTask.Citadel) && atHome;
        DateTimeOffset gathersAt = PilotMenu.GatherWaitsUntil(_massUpgradeBlockedUntil, _nextCitadelWorkAt);
        if (worksCitadels && _homeGoodsShort && credits >= MassUpgradePurse(HomeHasNoCitadelYet))
        {
            possible.Add(new(PilotMenu.Gather, string.Create(CultureInfo.InvariantCulture,
                $"Buy goods the home citadels lack for their next level. You have {credits:N0} credits for it. {Otherwise(PilotMenu.Gather, gathersAt)}")));
        }
        else if (worksCitadels && PilotMenu.VisitWorthOffering(_nextCitadelWorkAt, now, AllHomeCitadelsBuild))
        {
            possible.Add(new(PilotMenu.Citadels, $"Visit the home citadels and start what they can build. Otherwise the next visit is in {Minutes(_nextCitadelWorkAt)}."));
        }
        if (IsCorpCeo(currentAgentId) && atHome && !_sellOffFoundNothing && snapshot.HoldsTotal is > 0 && snapshot.HoldsEmpty == snapshot.HoldsTotal)
        {
            var spare = _planetSurvey
                .Where(seen => now - seen.Value.At < TimeSpan.FromHours(Tunable("sell_off.survey_max_age_hours")))
                .SelectMany(seen => seen.Value.Report.Production.Select(row => (seen.Key, row.Product, Units: CorpPlanetSellOff.Surplus(row))))
                .Where(item => item.Product is PlanetProduct.Organics or PlanetProduct.Equipment && item.Units >= snapshot.HoldsTotal &&
                               !HomeAsksFor.Contains(item.Product))
                .OrderByDescending(item => item.Units).FirstOrDefault();
            if (spare.Units > 0)
            {
                possible.Add(new(PilotMenu.Sell, string.Create(CultureInfo.InvariantCulture,
                    $"Sell the farms' spare goods: {spare.Key} can spare {spare.Units:N0} {spare.Product}. {Otherwise(PilotMenu.Sell, _nextSellOffAt)}")));
            }
        }
        if (IsCorpCeo(currentAgentId) && atHome && _planetTradeStage == PlanetTradeStage.None && _fuelDepotStage == "None" &&
            PilotMenu.PlanetToTrade(_planetSurvey
                .Where(seen => now - seen.Value.At < TimeSpan.FromHours(Tunable("sell_off.survey_max_age_hours")) && CorpPlanetTrade.HasTransWarp(seen.Value.Report))
                .Select(seen => (seen.Key, seen.Value.Report.PowerHops, seen.Value.Report.Production
                    .Where(row => row.Product is PlanetProduct.Organics or PlanetProduct.Equipment && !HomeAsksFor.Contains(row.Product)).Sum(row => (long)row.PlanetAmount)))) is { } traveller)
        {
            possible.Add(new(PilotMenu.PlanetTrade, string.Create(CultureInfo.InvariantCulture,
                $"Fly the planet {traveller.Planet} to a port and sell its goods: it holds {traveller.Goods:N0} units. {Otherwise(PilotMenu.PlanetTrade, _nextPlanetTradeAt)}")));
        }
        long keep = TreasuryDepositLine(MyDepositRole, SpareSwapUsable(snapshot.Ship?.ShipType)).Keep;
        if (credits >= keep + PilotMenu.SmallestDeposit && CorpHasFarms && HomeHasPlanet && !HomeHasNoCitadelYet && now >= _noCitadelUntil && !_flyingInterdictorHunter &&
            !TreasuryAwaitsGuard(credits, _treasuryUnguardedUntil, now) && now - _lastTreasuryDepositAt >= MinimumDepositSpacing)
        {
            possible.Add(new(PilotMenu.Bank, string.Create(CultureInfo.InvariantCulture,
                $"Deposit {credits - keep:N0} of the {credits:N0} credits you carry in the corp treasury.{(atHome ? string.Empty : " It takes a trip home.")}")));
        }
        if (RoleAllows(CorpTask.Defense) && atHome && credits >= DefenseCashFloor && snapshot.Ship?.Fighters is >= DefenseUnloadFighters and var aboard)
        {
            possible.Add(new(PilotMenu.Defend, string.Create(CultureInfo.InvariantCulture,
                $"Arm the home planets and gates from the {aboard:N0} fighters aboard. {Otherwise(PilotMenu.Defend, _nextDefenseRunAt)}")));
        }
        // Beside a colonizer the CEO leaves the runs to it; with nothing else to do, its holds are the corp's largest.
        if (_myRole == RoleOps && atHome && AwayFarmSector is null && CitadelForMyColonists is null && snapshot.HoldsTotal is >= 100 and var hold &&
            _planetFarm.Roles.Count > 0 && FarmStillGrows(_planetFarm.Roles.Keys, _planetFarm.RoleSaturated) && !PilotFetchesColonists && !_corpEarner)
        {
            PlanetProduct farm = PilotMenu.FarmForLoad(_planetFarm.Roles.Keys, _planetFarm.RoleSaturated, _planetFarm.RoleColonists, null, FarmsWorthLoads.ToHashSet());
            possible.Add(new(PilotMenu.Colonists, string.Create(CultureInfo.InvariantCulture,
                $"Fetch colonists from Terra for {PilotMenu.ColonistRunsLast.TotalMinutes:0} minutes, {hold} thousand a trip: {PilotMenu.FarmStands(_planetFarm.Roles[farm], farm, _planetFarm.RoleColonists.GetValueOrDefault(farm))}")));
        }
        possible.AddRange(FarmsToChoose());
        PilotMenuEntry carryOn = new(PilotMenu.CarryOn, sessionState.WorldTradeModeStarted
            ? "Go on trading at ports."
            : "Go on as you are; your ship waits for its routines.");
        return PilotMenu.Offer(possible, carryOn, _pilotChoseAt, _policy.Levels(now), now, due);
    }

    /// <summary>
    /// The pilot chooses which alien its ship goes after, when there are two or more that the hunt rules allow. They come in the rule's order, best first;
    /// that order decides when the pilot does not answer in time. Every hunt up to 2026-12-28 was picked without it.
    /// </summary>
    private async Task<(int Sector, int Fighters, string Text)> PilotPicksPreyAsync(string currentAgentId, GameSnapshot snapshot,
        IReadOnlyList<(int Sector, int Fighters, DateTimeOffset At, string Text)> prey, CancellationToken cancellationToken)
    {
        if (prey.Count == 0)
        {
            return default;
        }
        var first = (prey[0].Sector, prey[0].Fighters, prey[0].Text);
        if (prey.Count == 1 || pilotChoiceProvider is null || SmallBrain() is not { } brain)
        {
            return first;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PilotMenuEntry[] menu = prey.Take(PilotMenu.HuntsShown).Select(alien =>
        {
            HuntAssessment worth = AssessHunt(currentAgentId, alien.Fighters, SightingHull(alien.Text));
            string who = alien.Text[(alien.Text.IndexOf('|') + 1)..];
            int hullEnds = who.IndexOf(')');
            return new PilotMenuEntry(PilotMenu.Hunt(alien.Sector),
                PilotMenu.HuntFacts(hullEnds > 0 ? who[..(hullEnds + 1)] : who, now - alien.At, char.ToUpperInvariant(worth.Reason[0]) + worth.Reason[1..],
                    alien.Fighters, worth.CaptureCost));
        }).ToArray();
        var context = new PilotChoiceContext($"{_team.OwnTraderName ?? currentAgentId}, {(IsCorpCeo(currentAgentId) ? "CEO" : _myRole)}",
            string.Create(CultureInfo.InvariantCulture, $"{(HullName(snapshot.Ship?.ShipType) is { Length: > 0 } hullFlown ? hullFlown : "ship")}, {snapshot.Ship?.Fighters ?? 0:N0} fighters, {snapshot.Shields ?? 0:N0} shields"),
            snapshot.SynchronizedCredits ?? 0, [], menu) { AgentId = currentAgentId };
        PilotChoice choice;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(PilotMenu.HuntChoiceWait);
        try
        {
            choice = await pilotChoiceProvider.ChooseAsync(brain, context, wait.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The pilot of agent {AgentId} chose no prey: {Reason}", currentAgentId, exception.Message);
            return first;
        }
        int picked = prey.ToList().FindIndex(alien => alien.Sector == PilotMenu.HuntOf(choice.Choice));
        if (picked < 0)
        {
            return first;
        }
        // The model sometimes gives the id again for its reason: then the facts it chose by.
        string why = choice.Reason.Contains(' ', StringComparison.Ordinal) ? choice.Reason : menu[picked].Facts;
        RecordBrainOutcome(choice.InteractionId, $"Pilot chose {choice.Choice}: the hunt goes there{(picked == 0 ? ", as the rule would" : $", not to {first.Sector} as the rule would")}.");
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(now, "Pilot", $"Pilot chose {choice.Choice} of {menu.Length} aliens: {why}"),
                cancellationToken).ConfigureAwait(false);
        }
        return (prey[picked].Sector, prey[picked].Fighters, prey[picked].Text);
    }

    private async Task RunPilotChoiceAsync(
        string currentAgentId, AutonomousTestSessionState sessionState, GameSituationReport situation, CancellationToken cancellationToken)
    {
        if (pilotChoiceProvider is null || SmallBrain() is not { } brain)
        {
            return;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_pilotChoiceTask is { IsCompleted: true } finished)
        {
            _pilotChoiceTask = null;
            PilotChoice choice;
            try
            {
                choice = await finished.ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("The pilot of agent {AgentId} made no choice: {Reason}", currentAgentId, exception.Message);
                return;
            }
            await ApplyPilotChoiceAsync(currentAgentId, choice, BuildPilotMenu(currentAgentId, sessionState, situation), situation, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        if (_pilotChoiceTask is not null || now < _nextPilotChoiceAt)
        {
            return;
        }
        IReadOnlyList<PilotMenuEntry> menu = BuildPilotMenu(currentAgentId, sessionState, situation);
        if (menu.Count == 0 || situation.Snapshot is not { } snapshot)
        {
            return;
        }
        _nextPilotChoiceAt = now + PilotMenu.Every;
        var context = new PilotChoiceContext(
            $"{_team.OwnTraderName ?? currentAgentId}, {(IsCorpCeo(currentAgentId) ? "CEO" : _myRole)} ({CorpDuties.Format(MyDuties)})",
            string.Create(CultureInfo.InvariantCulture, $"{(HullName(snapshot.Ship?.ShipType) is { Length: > 0 } hullFlown ? hullFlown : "ship")}, {snapshot.Ship?.Fighters ?? 0:N0} fighters, {snapshot.Shields ?? 0:N0} shields"),
            snapshot.SynchronizedCredits ?? 0,
            _pilotLately.Where(item => now - item.At < TimeSpan.FromHours(1)).Select(item => $"{(now - item.At).TotalMinutes:0} minutes ago you chose {item.What}").ToArray(),
            menu) { AgentId = currentAgentId };
        IPilotChoiceProvider provider = pilotChoiceProvider;
        _pilotChoiceTask = Task.Run(() => provider.ChooseAsync(brain, context, CancellationToken.None), CancellationToken.None);
    }

    /// <summary>Carries a choice out while it is still on the menu: the ship may have moved on since it was asked.</summary>
    private async Task ApplyPilotChoiceAsync(string currentAgentId, PilotChoice choice, IReadOnlyList<PilotMenuEntry> menuNow,
        GameSituationReport situation, CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (choice.Choice != PilotMenu.CarryOn && menuNow.All(entry => entry.Id != choice.Choice))
        {
            RecordBrainOutcome(choice.InteractionId, $"Pilot chose {choice.Choice}: not carried out, it is no longer possible.");
            return;
        }
        _pilotLately.Enqueue((choice.Choice, now));
        while (_pilotLately.Count > 4)
        {
            _pilotLately.Dequeue();
        }
        switch (choice.Choice)
        {
            case PilotMenu.Gather:
                _massUpgradeBlockedUntil = now;
                _nextCitadelWorkAt = now;
                break;
            case PilotMenu.Citadels:
                _nextCitadelWorkAt = now;
                break;
            case PilotMenu.Sell:
                _nextSellOffAt = now;
                break;
            case PilotMenu.PlanetTrade:
                _nextPlanetTradeAt = now;
                break;
            case PilotMenu.Bank:
                _pilotBanksUntil = now.AddMinutes(10);
                break;
            case PilotMenu.Colonists:
                _pilotFetchesColonistsUntil = now + PilotMenu.ColonistRunsLast;
                break;
            case PilotMenu.Defend:
                _nextDefenseRunAt = now;
                break;
            case var farmChoice when PilotMenu.FarmOf(farmChoice) is { } farm:
                _pilotFarm = farm;
                _pilotFarmUntil = now + PilotMenu.FarmLasts;
                RecordBrainOutcome(choice.InteractionId, $"Pilot chose {choice.Choice}: the loads of the next {PilotMenu.FarmLasts.TotalMinutes:0} minutes go there.");
                if (agentStore is not null)
                {
                    await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(now, "Pilot", $"Pilot chose {choice.Choice}: {choice.Reason}"),
                        cancellationToken).ConfigureAwait(false);
                }
                return;
            default:
                RecordBrainOutcome(choice.InteractionId, "Pilot chose carry-on.");
                return;
        }
        _pilotChoseAt[choice.Choice] = now;
        _pilotFocus = PilotMenu.Focus(choice.Choice);
        _pilotFocusUntil = now + PilotFocus.Lasts;
        RecordBrainOutcome(choice.InteractionId, $"Pilot chose {choice.Choice}: its routine's wait was ended and it runs before other work.");
        statusStore?.SetActivity(currentAgentId, $"Pilot chose {choice.Choice}: {choice.Reason}", situation);
        if (agentStore is not null)
        {
            await agentStore.AppendJournalEntryAsync(currentAgentId, new AgentJournalEntry(now, "Pilot", $"Pilot chose {choice.Choice}: {choice.Reason}"),
                cancellationToken).ConfigureAwait(false);
        }
    }
}
