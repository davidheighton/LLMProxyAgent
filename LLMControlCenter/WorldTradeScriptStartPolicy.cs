using System;
using System.IO;
using LLMSurvivingProxyAgent.Core;

namespace MTC;

internal static class WorldTradeScriptStartPolicy
{
    internal const string ScriptReference = "trading-cashing/2-worldtrade.ts";

    public static bool IsWorldTradeScriptReference(string? scriptReference) =>
        string.Equals(
            (scriptReference ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/'),
            ScriptReference,
            StringComparison.OrdinalIgnoreCase);

    public static string? GetBlockReason(
        string scriptReference,
        GameAgentContextSnapshot context,
        int? starDockSector,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(context);

        string fileName = Path.GetFileName(scriptReference.Replace('\\', '/'));
        if (!fileName.Contains("worldtrade", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(fileName, "1_Trade.ts", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!context.Connected ||
            !string.Equals(context.CurrentPrompt, "Command", StringComparison.OrdinalIgnoreCase))
        {
            return "World Trade requires an authenticated TradeWars Command prompt.";
        }

        if (starDockSector is not > 0)
            return "World Trade is blocked until the StarDock sector is verified.";

        // The agent decides where its earner starts (a corp earner trades wherever it stands, 2026-11-29); only the
        // FedSpace sectors 1-10 other than StarDock stay closed.
        if (context.CurrentSector != starDockSector && context.CurrentSector is not > 10)
            return $"World Trade can only start at verified StarDock sector {starDockSector} or outside sectors 1-10.";

        string? scannerType = GameAgentScanPolicy.GetFreshScannerType(context, now);
        if (scannerType is null)
        {
            return "World Trade is blocked until a fresh synchronized ship status is available.";
        }

        if (!GameScannerType.HasLongRangeScanner(scannerType))
        {
            return "World Trade requires verified Density or Holo Scanner ownership.";
        }

        return null;
    }

    public static bool IsDensityOnlyScanner(
        GameAgentContextSnapshot context,
        DateTimeOffset now)
    {
        string? scannerType = GameAgentScanPolicy.GetFreshScannerType(context, now);
        return scannerType is not null &&
               GameScannerType.IsDensityScanner(scannerType) &&
               !GameScannerType.IsHoloScanner(scannerType);
    }
}
