using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ReplaySanitizer.Game;
using ReplaySanitizer.Ui;

namespace ReplaySanitizer;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/rsan";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;

    private readonly WindowSystem windowSystem = new("ReplaySanitizer");
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        this.Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        this.Config.Normalize();

        this.GamePaths = new GamePathProvider();
        this.DutyNames = new DutyNameResolver(DataManager);
        this.mainWindow = new MainWindow(this);
        this.windowSystem.AddWindow(this.mainWindow);

        CommandManager.AddHandler(Command, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "打开 ARR 录像隐私脱敏窗口",
        });

        PluginInterface.UiBuilder.Draw += this.OnDraw;
        PluginInterface.UiBuilder.OpenMainUi += this.OnOpenMainUi;
        PluginInterface.UiBuilder.OpenConfigUi += this.OnOpenMainUi;
    }

    public Configuration Config { get; }

    public GamePathProvider GamePaths { get; }

    public DutyNameResolver DutyNames { get; }

    public void SaveConfig()
    {
        this.Config.Normalize();
        PluginInterface.SavePluginConfig(this.Config);
    }

    private void OnCommand(string command, string args) => this.mainWindow.Toggle();

    private void OnDraw() => this.windowSystem.Draw();

    private void OnOpenMainUi() => this.mainWindow.IsOpen = true;

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= this.OnDraw;
        PluginInterface.UiBuilder.OpenMainUi -= this.OnOpenMainUi;
        PluginInterface.UiBuilder.OpenConfigUi -= this.OnOpenMainUi;
        CommandManager.RemoveHandler(Command);
        this.windowSystem.RemoveAllWindows();
        this.mainWindow.Dispose();
    }
}
