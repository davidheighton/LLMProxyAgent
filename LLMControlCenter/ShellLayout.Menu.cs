using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LLMSurvivingProxyAgent.Runtime;
using SkiaSharp;
using Core = TWXProxy.Core;

namespace MTC;
public partial class MainWindow
{
    // ── Menu bar ───────────────────────────────────────────────────────────

    private Menu BuildMenuBar()
    {
        var fileNew    = new MenuItem { Header = "_New Connection…" };
        fileNew.Click += (_, _) => _ = OnNewConnectionAsync();

        var fileNewWin    = new MenuItem { Header = "New _Window" };
        fileNewWin.Click += (_, _) => OpenNewWindowInNewProcess();

        var fileEdit = _fileEdit;
        _fileEdit.Click += (_, _) => _ = OnEditConnectionAsync();

        var fileOpen    = new MenuItem { Header = "_Open…" };
        fileOpen.Click += (_, _) => _ = OnOpenConnectionAsync();

        var fileOpenRecording = new MenuItem { Header = "Open _Recording..." };
        fileOpenRecording.Click += (_, _) => _ = OnOpenTerminalRecordingAsync();

        var fileSave    = new MenuItem { Header = "_Save" };
        fileSave.Click += (_, _) => _ = OnSaveConnectionAsync(saveAs: false);

        var fileSaveAs    = new MenuItem { Header = "Save _As…" };
        fileSaveAs.Click += (_, _) => _ = OnSaveConnectionAsync(saveAs: true);

        var fileResetGame = new MenuItem { Header = "_Reset Game…" };
        fileResetGame.Click += (_, _) => _ = OnResetGameAsync();

        var fileConnect    = _fileConnect;
        _fileConnect.Click += (_, _) => OnConnect();

        var fileDisconnect    = _fileDisconnect;
        _fileDisconnect.Click += (_, _) => OnDisconnect();

        var fileQuit    = new MenuItem { Header = "_Quit" };
        fileQuit.Click += (_, _) => Close();

        var filePrefs    = new MenuItem { Header = "_Preferences…" };
        filePrefs.Click += (_, _) => _ = OnPreferencesAsync();

        var helpAbout = new MenuItem { Header = "_About" };
        helpAbout.Click += (_, _) => _ = ShowAboutAsync();
        _controlCenterMenu.ItemsSource = new object[]
        {
            filePrefs,
            fileNewWin,
            new Separator(),
            helpAbout,
            new Separator(),
            fileQuit,
        };

        var fileMacros = new MenuItem { Header = "_Macros…" };
        fileMacros.Click += (_, _) => _ = OnMacrosAsync();

        var fileMenu = new MenuItem
        {
            Header = "_File",
            Items  = { fileNew, fileEdit, fileOpen, _recentMenu, fileOpenRecording, fileSave, fileSaveAs,
                       new Separator(), fileResetGame,
                       new Separator(), fileConnect, fileDisconnect,
                       new Separator(), fileMacros },
        };

        // Font submenu – enumerate system font families, let user pick one
        var fontSubItems = new List<MenuItem>();
        try
        {
            var families = SKFontManager.Default.GetFontFamilies();
            foreach (var name in families.OrderBy(n => n))
            {
                var fname = name; // capture
                var item  = new MenuItem { Header = fname };
                item.Click += (_, _) => SetTerminalFont(fname);
                fontSubItems.Add(item);
            }
        }
        catch { /* font enumeration not supported on this backend */ }

        var viewFont = new MenuItem { Header = "_Font" };
        if (fontSubItems.Count > 0)
            viewFont.ItemsSource = fontSubItems;
        else
            viewFont.IsEnabled = false;

        _viewFontSizeItems.Clear();
        var fontSizeSubItems = new List<MenuItem>();
        foreach (double size in TerminalFontSizeOptions)
        {
            double selectedSize = size;
            var item = new MenuItem { Header = FormatTerminalFontSize(selectedSize) };
            item.Click += (_, _) => SetTerminalFontSize(selectedSize);
            _viewFontSizeItems.Add((item, selectedSize));
            fontSizeSubItems.Add(item);
        }

        var viewFontSize = new MenuItem
        {
            Header = "Font Si_ze",
            ItemsSource = fontSizeSubItems,
        };
        RefreshTerminalFontSizeUi();

        var viewDbItem = new MenuItem { Header = "_Database..." };
        viewDbItem.Click += (_, _) => OnViewDatabase();

        var viewBubblesItem = new MenuItem { Header = "_Bubbles..." };
        viewBubblesItem.Click += (_, _) => OnViewBubbles();

        var viewCacheItem = new MenuItem { Header = "_Cache..." };
        viewCacheItem.Click += (_, _) => OnViewCache();
        var viewGameInfoItem = new MenuItem { Header = "_Game Info..." };
        viewGameInfoItem.Click += (_, _) => OnViewGameInfo();
        var viewAliensItem = new MenuItem { Header = "_Aliens..." };
        viewAliensItem.Click += (_, _) => OnViewAliens();
        _viewClearRecents.Click += (_, _) => OnViewClearRecents();

        _viewClassicSkin.Click += (_, _) => SetSkin(useCommandDeckSkin: false);
        _viewCommandDeckSkin.Click += (_, _) => SetSkin(useCommandDeckSkin: true);
        _viewCommWindow.Click += (_, _) => ToggleCommWindow();
        _viewNotes.Click += (_, _) => ToggleNotesPanel();
        _viewShowHaggleDetails.Click += async (_, _) => await ToggleShowHaggleDetailsAsync();
        _viewBottomBar.Click += (_, _) => ToggleBottomBar();
        var skinMenu = new MenuItem
        {
            Header = "_Skin",
            Items = { _viewClassicSkin, _viewCommandDeckSkin },
        };

        var viewMenu = new MenuItem
        {
            Header = "_View",
            Items  = { viewFont, viewFontSize, skinMenu, _viewCommWindow, _viewNotes, _viewShowHaggleDetails, _viewBottomBar, new Separator(), viewCacheItem, viewGameInfoItem, viewAliensItem, viewBubblesItem, viewDbItem, new Separator(), _viewClearRecents },
        };

        var mapViewItem = new MenuItem { Header = "_View Map" };
        mapViewItem.Click += (_, _) => OnViewMap();

        var mapMenu = new MenuItem
        {
            Header = "_Map",
            Items  = { mapViewItem },
        };

        var toolsFindItem = new MenuItem { Header = "_Find..." };
        toolsFindItem.Click += (_, _) => OnToolsFind();
        var toolsFindRouteItem = new MenuItem { Header = "Find _Route..." };
        toolsFindRouteItem.Click += (_, _) => OnToolsFindRoute();
        var toolsQCannonCalculatorItem = new MenuItem { Header = "_QCannon Calculator..." };
        toolsQCannonCalculatorItem.Click += (_, _) => OnToolsQCannonCalculator();
        var toolsConfigureStatusPanelItem = new MenuItem { Header = "Configure Status _Panel..." };
        toolsConfigureStatusPanelItem.Click += async (_, _) => await OnConfigureStatusPanelAsync();
        var toolsConfigureStatusBarItem = new MenuItem { Header = "Configure _Status Bar..." };
        toolsConfigureStatusBarItem.Click += async (_, _) => await OnConfigureStatusBarAsync();
        var toolsScriptDebuggerItem = new MenuItem { Header = "_Script Debugger" };
        toolsScriptDebuggerItem.Click += (_, _) => OnViewScriptDebugger();
        _toolsMenu.ItemsSource = new object[] { toolsFindItem, toolsFindRouteItem, toolsQCannonCalculatorItem, new Separator(), toolsConfigureStatusPanelItem, toolsConfigureStatusBarItem, toolsScriptDebuggerItem };
        RebuildAiMenu();

        _agentTerminalMenuItems =
        [
            fileMenu,
            _scriptsMenu,
            _proxyMenu,
            _botMenu,
            _quickMenu,
            _toolsMenu,
            _aiMenu,
            mapMenu,
            viewMenu,
        ];

        var menu = new Menu
        {
            Background = BgSidebar,
            Foreground = FgKey,
            Items      = { _controlCenterMenu },
        };

        RefreshCommWindowMenuState();
        RefreshNotesMenuState();
        return menu;
    }

    private Control BuildMenuBarHost()
    {
        var layout = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                new ColumnDefinition { Width = GridLength.Auto },
            },
        };

        _menuBar.HorizontalAlignment = HorizontalAlignment.Stretch;
        _menuBar.VerticalAlignment = VerticalAlignment.Stretch;
        Grid.SetColumn(_menuBar, 0);
        layout.Children.Add(_menuBar);

        _statusMacroHost.Margin = new Thickness(0, 4, 0, 4);
        _statusMacroHost.VerticalAlignment = VerticalAlignment.Center;
        _statusMacroHost.Child = BuildStatusMacroBox();

        _menuFontSizeFrame.Margin = new Thickness(0, 4, 0, 4);
        _menuFontSizeFrame.VerticalAlignment = VerticalAlignment.Center;
        BuildMenuFontSizeBox();

        _statusMacrosFrame.Margin = new Thickness(0, 4, 0, 4);
        _statusMacrosFrame.VerticalAlignment = VerticalAlignment.Center;
        _statusMapFrame.Margin = new Thickness(0, 4, 0, 4);
        _statusMapFrame.VerticalAlignment = VerticalAlignment.Center;
        _statusStopAllFrame.Margin = new Thickness(0, 4, 0, 4);
        _statusStopAllFrame.VerticalAlignment = VerticalAlignment.Center;
        _statusCommFrame.Margin = new Thickness(0, 4, 0, 4);
        _statusCommFrame.VerticalAlignment = VerticalAlignment.Center;
        _statusBotFrame.Margin = new Thickness(0, 4, 0, 4);
        _statusBotFrame.VerticalAlignment = VerticalAlignment.Center;
        _statusHaggleFrame.Margin = new Thickness(0, 4, 0, 4);
        _statusHaggleFrame.VerticalAlignment = VerticalAlignment.Center;
        _statusAgentPauseFrame.Margin = new Thickness(0, 4, 0, 4);
        _statusAgentPauseFrame.VerticalAlignment = VerticalAlignment.Center;
        _statusAgentLearnFrame.Margin = new Thickness(0, 4, 0, 4);
        _statusAgentLearnFrame.VerticalAlignment = VerticalAlignment.Center;
        _statusLivePausedFrame.Margin = new Thickness(0, 4, 0, 4);
        _statusLivePausedFrame.VerticalAlignment = VerticalAlignment.Center;
        _statusRedAlertFrame.Margin = new Thickness(0, 4, 8, 4);
        _statusRedAlertFrame.VerticalAlignment = VerticalAlignment.Center;

        Control recordButton = BuildTerminalRecordButton();
        var rightTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                recordButton,
                _statusMapFrame,
                _statusBotFrame,
                _statusHaggleFrame,
                _statusAgentPauseFrame,
                _statusAgentLearnFrame,
                _statusCommFrame,
                _statusStopAllFrame,
                _statusMacrosFrame,
                _statusMacroHost,
                _statusLivePausedFrame,
                _statusRedAlertFrame,
            },
        };
        _sessionMenuBarTools = rightTools;
        rightTools.IsVisible = _activeWorkspaceView == WorkspaceView.AgentTerminal;
        Grid.SetColumn(rightTools, 1);
        layout.Children.Add(rightTools);

        return layout;
    }

    private void OnViewMap()
    {
        if (_mapWindow != null)
        {
            _mapWindow.Show();
            _mapWindow.Activate();
            return;
        }

        _mapWindow = new MapWindow(
            () => _state.Sector,
            () => _sessionDb,
            () => _state);
        _mapWindow.Closed += (_, _) =>
        {
            _mapWindow = null;
            UpdateTerminalLiveSelector();
        };
        ShowOwnedChildWindow(_mapWindow);
        UpdateTerminalLiveSelector();
    }

    private void OnToolsFindRoute()
    {
        var win = new RouteWindow(
            () => _sessionDb,
            () => _state.Sector,
            () => _state);
        ShowOwnedChildWindow(win);
    }

    private void OnToolsFind()
    {
        if (_dataMiningWindow is { IsVisible: true })
        {
            _dataMiningWindow.Activate();
            return;
        }

        _dataMiningWindow = new DataMiningWindow(
            () => _sessionDb,
            () => _state.Sector,
            () => _state);
        _dataMiningWindow.Closed += (_, _) => _dataMiningWindow = null;
        ShowOwnedChildWindow(_dataMiningWindow);
    }

    private void OnToolsQCannonCalculator()
    {
        if (_qCannonCalculatorWindow is { IsVisible: true })
        {
            _qCannonCalculatorWindow.Activate();
            return;
        }

        _qCannonCalculatorWindow = new QCannonCalculatorWindow();
        _qCannonCalculatorWindow.Closed += (_, _) => _qCannonCalculatorWindow = null;
        ShowOwnedChildWindow(_qCannonCalculatorWindow);
    }

    private void OnViewBubbles()
    {
        var win = new BubblesWindow(
            () => _sessionDb,
            () => _state.Sector,
            () => _state,
            () => Math.Max(1, _embeddedGameConfig?.BubbleMinSize ?? 5),
            () => Math.Max(1, _embeddedGameConfig?.BubbleSize ?? Core.ModBubble.DefaultMaxBubbleSize),
            (minSize, maxSize) =>
            {
                _embeddedGameConfig ??= new EmbeddedGameConfig();
                _embeddedGameConfig.BubbleMinSize = Math.Max(1, minSize);
                _embeddedGameConfig.BubbleSize = Math.Max(1, maxSize);
                _embeddedGameConfig.BubbleSizeCustomized = true;
                _ = SaveCurrentGameConfigAsync();
            },
            () => Math.Max(1, _embeddedGameConfig?.DeadEndMinSize ?? 2),
            () => Math.Max(1, _embeddedGameConfig?.DeadEndMaxSize ?? Core.ModBubble.DefaultMaxBubbleSize),
            (minSize, maxSize) =>
            {
                _embeddedGameConfig ??= new EmbeddedGameConfig();
                _embeddedGameConfig.DeadEndMinSize = Math.Max(1, minSize);
                _embeddedGameConfig.DeadEndMaxSize = Math.Max(1, maxSize);
                _ = SaveCurrentGameConfigAsync();
            },
            () => Math.Max(1, _embeddedGameConfig?.TunnelMinSize ?? 2),
            () => Math.Max(1, _embeddedGameConfig?.TunnelMaxSize ?? Core.ModBubble.DefaultMaxBubbleSize),
            (minSize, maxSize) =>
            {
                _embeddedGameConfig ??= new EmbeddedGameConfig();
                _embeddedGameConfig.TunnelMinSize = Math.Max(1, minSize);
                _embeddedGameConfig.TunnelMaxSize = Math.Max(1, maxSize);
                _ = SaveCurrentGameConfigAsync();
            });
        ShowOwnedChildWindow(win);
    }

    private void OnViewCache()
    {
        if (_cacheWindow is { IsVisible: true })
        {
            _cacheWindow.Activate();
            return;
        }

        _cacheWindow = new CacheWindow(CaptureCacheWindowSnapshot);
        _cacheWindow.Closed += (_, _) => _cacheWindow = null;
        ShowOwnedChildWindow(_cacheWindow);
    }

    private void OnViewAliens()
    {
        if (_aliensWindow is { IsVisible: true })
        {
            _aliensWindow.Activate();
            return;
        }

        _aliensWindow = new AliensWindow(() => _sessionDb);
        _aliensWindow.Closed += (_, _) => _aliensWindow = null;
        ShowOwnedChildWindow(_aliensWindow);
    }

    private CacheWindowSnapshot CaptureCacheWindowSnapshot()
    {
        Core.ScriptCacheSnapshot snapshot = Core.ScriptCmp.CaptureCacheSnapshot();
        IReadOnlyList<MTC.mombot.mombotPrewarmModule> prewarmModules = _mombot.GetPrewarmModules();
        var prewarmCommandsByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (MTC.mombot.mombotPrewarmModule module in prewarmModules)
        {
            string fullPath = Path.GetFullPath(module.ScriptPath);
            if (!prewarmCommandsByPath.ContainsKey(fullPath))
                prewarmCommandsByPath[fullPath] = module.CommandName;
        }

        var preloadEntries = new List<CacheDisplayEntry>();
        var vmEntries = new List<CacheDisplayEntry>();

        foreach (Core.ScriptCacheEntrySnapshot entry in snapshot.Entries)
        {
            string fullPath = string.IsNullOrWhiteSpace(entry.ScriptPath)
                ? string.Empty
                : Path.GetFullPath(entry.ScriptPath);

            if (entry.Kind == Core.ScriptCacheKind.Compiled &&
                prewarmCommandsByPath.TryGetValue(fullPath, out string? commandName))
            {
                preloadEntries.Add(new CacheDisplayEntry(
                    commandName,
                    BuildCachePathLabel(entry.ScriptPath),
                    "preload",
                    entry.EstimatedBytes));
                continue;
            }

            vmEntries.Add(new CacheDisplayEntry(
                entry.DisplayName,
                BuildCachePathLabel(entry.ScriptPath),
                entry.Kind == Core.ScriptCacheKind.Source ? "source" : "compiled",
                entry.EstimatedBytes));
        }

        preloadEntries.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        vmEntries.Sort(static (left, right) =>
        {
            int byName = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return byName != 0
                ? byName
                : StringComparer.OrdinalIgnoreCase.Compare(left.Subtitle, right.Subtitle);
        });

        return new CacheWindowSnapshot(
            preloadEntries,
            vmEntries,
            preloadEntries.Sum(static entry => entry.Bytes),
            vmEntries.Sum(static entry => entry.Bytes));
    }

    private static string BuildCachePathLabel(string scriptPath)
    {
        if (string.IsNullOrWhiteSpace(scriptPath))
            return string.Empty;

        string normalized = Path.GetFullPath(scriptPath).Replace('\\', '/');
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return normalized;

        int take = Math.Min(4, parts.Length);
        return string.Join("/", parts[^take..]);
    }

    private void OnViewClearRecents()
    {
        _appPrefs.RecentFiles.Clear();
        _appPrefs.Save();
        RebuildRecentMenu();
    }

    private void QueueFinderPrewarm(Core.ModDatabase? db)
    {
        if (db == null)
            return;

        int configuredBubbleMaxSize = Math.Max(1, _embeddedGameConfig?.BubbleSize ?? Core.ModBubble.DefaultMaxBubbleSize);
        int configuredDeadEndMaxSize = Math.Max(1, _embeddedGameConfig?.DeadEndMaxSize ?? Core.ModBubble.DefaultMaxBubbleSize);
        int configuredTunnelMaxSize = Math.Max(1, _embeddedGameConfig?.TunnelMaxSize ?? Core.ModBubble.DefaultMaxBubbleSize);
        int bubbleMaxSize = Math.Min(configuredBubbleMaxSize, FinderPrewarmMaxSize);
        int deadEndMaxSize = Math.Min(configuredDeadEndMaxSize, FinderPrewarmMaxSize);
        int tunnelMaxSize = Math.Min(configuredTunnelMaxSize, FinderPrewarmMaxSize);
        const bool allowSeparatedByGates = true;

        FinderPrewarmKey prewarmKey = new(
            db.DatabasePath,
            db.ChangeStamp,
            bubbleMaxSize,
            deadEndMaxSize,
            tunnelMaxSize,
            allowSeparatedByGates);

        lock (_finderPrewarmSync)
        {
            if (_lastFinderPrewarmKey == prewarmKey)
                return;

            _lastFinderPrewarmKey = prewarmKey;
        }

        _ = Task.Run(() =>
        {
            try
            {
                string capMessage = configuredBubbleMaxSize != bubbleMaxSize ||
                                    configuredDeadEndMaxSize != deadEndMaxSize ||
                                    configuredTunnelMaxSize != tunnelMaxSize
                    ? $" configured=({configuredBubbleMaxSize},{configuredDeadEndMaxSize},{configuredTunnelMaxSize})"
                    : string.Empty;
                Core.GlobalModules.DebugLog(
                    $"[MTC.FinderPrewarm] start db={db.DatabasePath} bubbleMax={bubbleMaxSize} deadEndMax={deadEndMaxSize} tunnelMax={tunnelMaxSize}{capMessage} allowSeparated={allowSeparatedByGates}\n");
                _ = Core.ProxyGameOperations.GetBubbles(db, bubbleMaxSize, allowSeparatedByGates);
                _ = Core.ProxyGameOperations.GetDeadEnds(db, deadEndMaxSize);
                _ = Core.ProxyGameOperations.GetTunnels(db, tunnelMaxSize);
                Core.GlobalModules.DebugLog($"[MTC.FinderPrewarm] done db={db.DatabasePath}\n");
            }
            catch (Exception ex)
            {
                Core.GlobalModules.DebugLog($"[MTC.FinderPrewarm] failed: {ex}\n");
            }
        });
    }

    private void OnViewDatabase()
    {
        var win = new SectorInfoWindow(
            () => _sessionDb,
            () => _state.Sector);
        ShowOwnedChildWindow(win);
    }

    private void OnViewGameInfo()
    {
        var win = new GameInfoWindow(() => _sessionDb, () => _state, () => _embeddedGameConfig?.Variables);
        ShowOwnedChildWindow(win);
    }

    private void OnViewScriptDebugger()
    {
        if (_scriptDebuggerWindow is { IsVisible: true })
        {
            _scriptDebuggerWindow.Activate();
            return;
        }

        _scriptDebuggerWindow = new ScriptDebuggerWindow(
            () => CurrentInterpreter,
            () => DeriveGameName(),
            scriptId => Core.ProxyGameOperations.PauseScriptById(CurrentInterpreter, scriptId),
            scriptId => Core.ProxyGameOperations.ResumeScriptById(CurrentInterpreter, scriptId));
        _scriptDebuggerWindow.Closed += (_, _) => _scriptDebuggerWindow = null;
        ShowOwnedChildWindow(_scriptDebuggerWindow, activate: false);
    }

    // ── Sidebar ────────────────────────────────────────────────────────────

}
