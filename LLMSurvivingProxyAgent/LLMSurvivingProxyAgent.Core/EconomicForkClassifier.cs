using System.Security.Cryptography;
using System.Text.Json;

namespace LLMSurvivingProxyAgent.Core;

public static class EconomicForkClassifier
{
    public static EconomicFork Classify(AutonomousTestActionContext context, EconomicForkEvidence evidence)
    {
        var report = context.Situation;
        var ship = report.Snapshot;
        var reasons = new List<string>();
        var options = new List<EconomicOption>();
        var unknown = false;

        EconomicFork Finish(EconomicForkKind kind, string? reason = null)
        {
            if (reason is not null)
                reasons.Add(reason);

            // Canonicalize sets, omitting heartbeat clocks, inference availability and preferences.
            var material = new
            {
                EconomicFork.Version, kind, evidence.ScopeKey, context.AgentId, context.TeamId,
                context.CorpRole, context.ActiveObjective?.Goal, report.CurrentPrompt, ship?.CurrentSector,
                ship?.Turns, ship?.SynchronizedCredits, ship?.HoldsTotal, ship?.HoldsEmpty, ship?.FuelOre,
                ship?.Equipment, ship?.Organics, ship?.Shields, ship?.Ship?.Fighters, ship?.Ship?.ShipType,
                context.PortTradeOpportunity, context.StarDockSector, evidence.ClassZeroSector,
                options, HardReasons = reasons.Where(r => !r.StartsWith("prefer:", StringComparison.Ordinal)).Order(StringComparer.Ordinal)
            };
            string fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(material)));
            return new(kind, fingerprint, [.. options], [.. reasons], context, evidence);
        }

        if (evidence.Emergency == true || report.Presence == GamePresenceState.Disconnected)
            return Finish(EconomicForkKind.Emergency, "hard:emergency-or-disconnect");
        if (evidence.MandatoryReason is not null)
            return Finish(EconomicForkKind.Mandatory, $"hard:commitment:{evidence.MandatoryReason}");
        if (context.ActiveTravel is not null || context.WorldTradeModeRunning ||
            context.StarDockShopperStage != StarDockShopperStage.Inactive ||
            context.RefurbMenuStage != AutonomousRefurbMenuStage.Inactive || report.ScriptInputPrompt is not null)
            return Finish(EconomicForkKind.Mandatory, "hard:input-owned");
        if (!context.GameActionsEnabled || evidence.ControlAvailable == false)
            return Finish(EconomicForkKind.Blocked, "hard:control");
        if (evidence.Emergency is null || evidence.ControlAvailable is null)
            return Finish(EconomicForkKind.Indeterminate, "unknown:safety-or-control");
        if (context.ActiveObjective is null || string.IsNullOrWhiteSpace(context.ActiveObjective.Goal))
            return Finish(EconomicForkKind.Indeterminate, "unknown:objective");
        if (report.Presence != GamePresenceState.Connected ||
            report.Authentication != GameAuthenticationState.Authenticated ||
            report.Synchronization != GameSynchronizationState.Healthy ||
            ship?.CurrentSector is not > 0 || ship.Authenticated == false || !GameSnapshotValidation.IsValid(ship) ||
            !string.Equals(report.CurrentPrompt, "Command", StringComparison.OrdinalIgnoreCase) ||
            report.CurrentPromptObservedAt is not { } seen ||
            seen == default || seen > evidence.Now || ship.ObservedAt == default || ship.ObservedAt > evidence.Now ||
            evidence.Now >= evidence.FreshUntil || evidence.PromptReady != true)
            return Finish(EconomicForkKind.Indeterminate, "unknown:fresh-command");
        if (evidence.RoleAllowed != true)
            return Finish(evidence.RoleAllowed is null ? EconomicForkKind.Indeterminate : EconomicForkKind.Blocked, "hard:role");
        if (evidence.ShipViable != true)
            return Finish(evidence.ShipViable is null ? EconomicForkKind.Indeterminate : EconomicForkKind.Blocked, "hard:ship");

        var prohibited = new HashSet<EconomicOptionKind>();
        var required = new HashSet<EconomicOptionKind>();
        foreach (var constraint in evidence.Constraints)
        {
            if (constraint is null || string.IsNullOrWhiteSpace(constraint.RuleId) ||
                string.IsNullOrWhiteSpace(constraint.Reason) || !Enum.IsDefined(constraint.Rule) ||
                !Enum.IsDefined(constraint.Approach))
                return Finish(EconomicForkKind.Indeterminate, "unknown:constraint");
            if (constraint.Rule == EconomicRule.Require)
                required.Add(constraint.Approach);
            if (constraint.Rule == EconomicRule.Prohibit)
                prohibited.Add(constraint.Approach);
            var strength = constraint.Rule == EconomicRule.Prefer ? "prefer" : "hard";
            reasons.Add($"{strength}:{constraint.RuleId}:{constraint.Rule}:{constraint.Approach}:{constraint.Reason}");
        }
        if (required.Count > 1 || required.Overlaps(prohibited))
            return Finish(EconomicForkKind.Blocked, "hard:conflicting-constraints");
        if (required.Count != 0)
            return Finish(EconomicForkKind.Mandatory);

        void Missing(string fact)
        {
            unknown = true;
            reasons.Add($"unknown:{fact}");
        }

        void Sale()
        {
            if (prohibited.Contains(EconomicOptionKind.Sell))
                return;
            if (context.PortTradeAttemptedAtCurrentSector)
                reasons.Add("hard:sale-attempted");
            else if (!evidence.SaleAssessed)
                Missing("sale-assessment");
            else if (context.PortTradeOpportunity is not { SellingExistingCargo: true, FollowUpBuyProduct: null,
                FollowUpPartnerSector: null } sale || (sale.TradeSector ?? ship.CurrentSector) != ship.CurrentSector ||
                sale.RouteSector is not null)
                reasons.Add("hard:no-simple-local-sale");
            else
            {
                int? quantity = sale.Product switch
                {
                    TradeProduct.FuelOre => ship.FuelOre,
                    TradeProduct.Organics => ship.Organics,
                    TradeProduct.Equipment => ship.Equipment,
                    _ => null
                };
                if (quantity <= 0 || quantity > ship.HoldsTotal)
                    reasons.Add("hard:invalid-cargo");
                else if (evidence.CargoReserved == true)
                    reasons.Add("hard:reserved-cargo");
                else if (evidence.SaleVerified == false)
                    reasons.Add("hard:no-verified-buyer");
                else if (evidence.GoalAllowsSale == false)
                    reasons.Add("hard:sale-goal");
                else if (quantity is null || ship.HoldsTotal is null || evidence.CargoReserved is null || evidence.SaleVerified is null ||
                    evidence.GoalAllowsSale is null)
                    Missing("sale-proof");
                else
                    options.Add(new("sell", EconomicOptionKind.Sell, 0, sale.Product, quantity.Value));
            }
        }

        void Travel()
        {
            if (prohibited.Contains(EconomicOptionKind.Travel))
                return;
            if (!evidence.TravelAssessed)
                Missing("travel-assessment");
            else if (context.TravelDestinations.Count == 0)
                reasons.Add("hard:no-listed-route");
            else if (evidence.UpgradeNeeded == false)
                reasons.Add("hard:no-upgrade-needed");
            else if (evidence.UpgradeFunded == false || ship.SynchronizedCredits <= 0)
                reasons.Add("hard:unfunded-upgrade");
            else if (evidence.MoveWithinBudget == false || ship.Turns == 0)
                reasons.Add("hard:move-budget");
            else if (evidence.GoalAllowsUpgrade == false)
                reasons.Add("hard:upgrade-goal");
            else
            {
                foreach (var group in context.TravelDestinations.GroupBy(d => d.Sector).OrderBy(g => g.Key))
                {
                    int target = group.Key;
                    if (target <= 0 || target == ship.CurrentSector ||
                        (target != context.StarDockSector && target != evidence.ClassZeroSector) ||
                        !group.Any(d => d.Hops == 1))
                        reasons.Add(FormattableString.Invariant($"hard:not-direct-upgrade:{target}"));
                    else if (group.Any(d => !d.VerifiedDirectRoute || d.Hops != 1))
                        Missing(FormattableString.Invariant($"route-provenance:{target}"));
                    else if (evidence.UpgradeNeeded is null || evidence.UpgradeFunded is null ||
                        evidence.MoveWithinBudget is null || evidence.GoalAllowsUpgrade is null ||
                        ship.SynchronizedCredits is null || ship.Turns is null)
                        Missing("upgrade-proof");
                    else
                        options.Add(new(FormattableString.Invariant($"travel:{target}"), EconomicOptionKind.Travel, target));
                }
            }
        }

        Sale();
        Travel();
        // Two proven approaches are a fork whatever else is unproven; missing evidence matters only while it could still make one.
        return Finish(options.Select(o => o.Kind).Distinct().Count() switch
        {
            > 1 => EconomicForkKind.Multiple,
            _ when unknown => EconomicForkKind.Indeterminate,
            1 => EconomicForkKind.Single,
            _ => EconomicForkKind.Blocked
        });
    }
}
