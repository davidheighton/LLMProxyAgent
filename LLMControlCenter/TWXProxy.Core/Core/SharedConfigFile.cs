using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace TWXProxy.Core;

public static class SharedConfigFile
{
    public const string RootElementName = "TwxProxyConfig";
    public const string SharedPathsSectionName = "SharedPaths";
    public const string MtcPrefsSectionName = "MtcPrefs";
    public const string TwxpPrefsSectionName = "TwxpPrefs";
    public const string TwxpConfigSectionName = "TwxpCfg";

    public static XDocument CreateEmptyDocument()
        => new(new XElement(RootElementName));

    // Several MTC instances share one config file. A read that met another instance's half-written file used to come
    // back empty, and the next save wrote that empty document back (observed 2026-11-28 13:48: ScriptsDirectory reset to
    // the default "scripts" folder, and one agent's World Trade failed 83 times). Reads retry; saves replace atomically.
    private const int LoadAttempts = 20;
    private static readonly TimeSpan LoadRetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// The config document, or an empty one when no file exists. An existing file that stays unreadable throws rather than
    /// passing for empty, so no caller saves an empty document over it.
    /// </summary>
    public static XDocument LoadOrCreate(string? path = null)
    {
        string resolvedPath = path ?? SharedPaths.ConfigFilePath;
        return File.Exists(resolvedPath) ? LoadWithRetry(resolvedPath) : CreateEmptyDocument();
    }

    private static XDocument LoadWithRetry(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return XDocument.Load(path);
            }
            catch (Exception exception) when (attempt < LoadAttempts && exception is IOException or System.Xml.XmlException or UnauthorizedAccessException)
            {
                System.Threading.Thread.Sleep(LoadRetryDelay);
            }
        }
    }

    public static XDocument LoadFirstExisting(IEnumerable<string> candidatePaths)
    {
        foreach (string candidatePath in candidatePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(candidatePath))
                return LoadWithRetry(candidatePath);
        }

        return CreateEmptyDocument();
    }

    public static XElement? GetSection(XDocument document, string sectionName)
    {
        XElement? root = document.Root;
        if (root == null)
            return null;

        if (string.Equals(root.Name.LocalName, sectionName, StringComparison.OrdinalIgnoreCase))
            return root;

        if (string.Equals(root.Name.LocalName, RootElementName, StringComparison.OrdinalIgnoreCase))
        {
            return root.Elements()
                .FirstOrDefault(element => string.Equals(
                    element.Name.LocalName,
                    sectionName,
                    StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    public static void ReplaceSection(XDocument document, string sectionName, XElement replacement)
    {
        XElement root = EnsureRoot(document);
        root.Elements()
            .Where(element => string.Equals(
                element.Name.LocalName,
                sectionName,
                StringComparison.OrdinalIgnoreCase))
            .Remove();
        root.Add(new XElement(replacement));
    }

    public static void Save(XDocument document, string? path = null)
    {
        string resolvedPath = path ?? SharedPaths.ConfigFilePath;
        EnsureRoot(document);
        Directory.CreateDirectory(Path.GetDirectoryName(resolvedPath)!);
        // Write a temporary file and swap it in, so a reader in another instance sees the old file or the new one, never
        // a half-written one.
        string temporaryPath = $"{resolvedPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        document.Save(temporaryPath);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporaryPath, resolvedPath, overwrite: true);
                return;
            }
            catch (Exception exception) when (attempt < LoadAttempts && exception is IOException or UnauthorizedAccessException)
            {
                System.Threading.Thread.Sleep(LoadRetryDelay);
            }
            catch
            {
                try { File.Delete(temporaryPath); } catch { }
                throw;
            }
        }
    }

    private static XElement EnsureRoot(XDocument document)
    {
        if (document.Root == null)
        {
            var root = new XElement(RootElementName);
            document.Add(root);
            return root;
        }

        if (string.Equals(document.Root.Name.LocalName, RootElementName, StringComparison.OrdinalIgnoreCase))
            return document.Root;

        XElement legacySection = new(document.Root);
        document.RemoveNodes();
        var wrappedRoot = new XElement(RootElementName, legacySection);
        document.Add(wrappedRoot);
        return wrappedRoot;
    }
}
