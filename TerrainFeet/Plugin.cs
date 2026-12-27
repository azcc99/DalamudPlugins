// GNU AGPL v3 or later.
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace TerrainFeet;

public sealed class Config : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool Enabled = true, Others = true, Walking = true, Emotes, SoftKnee = true, ShowRays, InGpose, RealSteps = true;
    public float SideTilt = 0f, Skirt = 1f, MoveSmooth = 0.75f, StopTime = 0.7f, StandDrop = 0.5f;
}

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface Pi { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState Client { get; private set; } = null!;
    [PluginService] internal static ICondition Conditions { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider Interop { get; private set; } = null!;
    [PluginService] internal static ISigScanner Scanner { get; private set; } = null!;
    [PluginService] internal static IGameGui Gui { get; private set; } = null!;
    [PluginService] internal static IDataManager Data { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private readonly Config config;
    private readonly FootIk feet = new();
    private readonly BodyDrop body = new();
    private readonly WorldGround world = new();
    private bool wasGpose;
    private readonly List<(Vector3 At, float Hit, float Model)> rays = new();
    private bool open;

    public Plugin()
    {
        config = Pi.GetPluginConfig() as Config ?? new Config();
        Commands.AddHandler("/footik", new CommandInfo((_, _) => open = !open) { HelpMessage = "Open Terrain Feet settings." });
        Pi.UiBuilder.DisableGposeUiHide = true;
        Framework.Update += Update;
        Pi.UiBuilder.Draw += Draw;
        Pi.UiBuilder.OpenConfigUi += Open;
        Pi.UiBuilder.OpenMainUi += Open;
    }

    private void Open() => open = true;

    private void Update(IFramework fw)
    {
        var gpose = Client.IsGPosing;
        // Entering or leaving GPose swaps the actors: start clean.
        if (gpose != wasGpose) { feet.Release(); body.Release(); wasGpose = gpose; }
        // The game can report "watching a cutscene" inside GPose, so those flags only count outside it.
        var cutscene = Conditions[ConditionFlag.OccupiedInCutSceneEvent] || Conditions[ConditionFlag.WatchingCutscene]
            || Conditions[ConditionFlag.WatchingCutscene78];
        var on = config.Enabled && Client.IsLoggedIn && (gpose ? config.InGpose : !cutscene && !Conditions[ConditionFlag.Mounted])
            && !Conditions[ConditionFlag.BetweenAreas] && !Conditions[ConditionFlag.BetweenAreas51];
        var aloft = !gpose && (Conditions[ConditionFlag.InFlight] || Conditions[ConditionFlag.Diving] || Conditions[ConditionFlag.Swimming]);
        feet.RollStrength = config.SideTilt;
        feet.SoftKnee = config.SoftKnee;
        feet.Emotes = config.Emotes;
        feet.MoveSmooth = config.MoveSmooth;
        feet.StopTime = config.StopTime;
        feet.StandDrop = config.StandDrop;
        feet.GPose = gpose;
        feet.World = config.RealSteps ? world : null;
        feet.Frame(Interop, Scanner, on, config.Others, config.Skirt, (float)fw.UpdateDelta.TotalSeconds, aloft, body, config.Walking);
        world.Frame(on && config.RealSteps, Client.IsLoggedIn, Client.TerritoryType, feet.GroundPoints, Data);
        if (on && !feet.Failed) body.Apply(); else body.Release();
    }

    private void Draw()
    {
        if (config.ShowRays && config.Enabled) DrawRays();
        if (!open) return;
        if (ImGui.Begin("Terrain Feet", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            var changed = ImGui.Checkbox("Enabled", ref config.Enabled);
            changed |= Toggle("Enable in GPose", ref config.InGpose, "Also adjust the feet of characters in Group Pose. Turn it off if you are posing legs by hand in a posing tool.");
            changed |= Toggle("Detect real stair steps", ref config.RealSteps, "Reads the zone's 3D models so feet rest on each visible step, not the invisible ramp the game collides with. Uses more CPU and memory.");
            changed |= Toggle("Nearby characters too", ref config.Others, "Also adjust up to 10 of the closest characters within 20 yalms, not only yours.");
            changed |= Toggle("While walking and running", ref config.Walking, "Keep adjusting while moving. Off, the effect fades out once you move.");
            changed |= Slider("Stair smoothing while moving", ref config.MoveSmooth, "Higher gives smoother walking and running on stairs, but feet follow individual steps less closely. 0 follows every step. Standing is not affected.");
            changed |= Slider("Stop transition (seconds)", ref config.StopTime, "How long feet and body take to settle after you stop. Higher is gentler.");
            changed |= Slider("Body drop when standing", ref config.StandDrop, "How far the body lowers on uneven ground. Lower means less dip, but the lower foot may not quite reach.");
            changed |= Toggle("During standing emotes", ref config.Emotes, "Adjust during looping emotes and performances where the character stays on their feet.");
            changed |= Toggle("Soft knee", ref config.SoftKnee, "Eases the leg as it approaches full stretch, so the knee does not snap straight when reaching down.");
            changed |= Slider("Sideways foot tilt", ref config.SideTilt, "Rolls the foot left or right to lie flat on ground that slopes across it. 0 is off, 1 is full (up to 15 degrees).");
            changed |= Slider("Skirt follows leg", ref config.Skirt, "How much skirt and coat bones move with the thigh, to reduce legs poking through. 0 leaves them alone.");
            changed |= Toggle("Show ground rays", ref config.ShowRays, "Debug dots under your feet: yellow is the game's collision, green is the model surface.");
            if (changed) Pi.SavePluginConfig(config);
            ImGui.Separator();
            ImGui.TextUnformatted($"{feet.Status}  Characters: {feet.Characters}, adjusting: {feet.Adjusting}");
            ImGui.TextUnformatted($"Models: {world.Status}");
            ImGui.TextUnformatted($"Largest body drop: {feet.LargestDrop * 100f:0} cm, foot move: {feet.LargestLift * 100f:0} cm");
        }
        ImGui.End();
    }

    private static bool Toggle(string label, ref bool value, string help)
    {
        var changed = ImGui.Checkbox(label, ref value);
        Help(help);
        return changed;
    }

    private static bool Slider(string label, ref float value, string help)
    {
        var changed = ImGui.SliderFloat(label, ref value, 0f, 1f);
        Help(help);
        return changed;
    }

    // Tooltip for the control drawn just before.
    private static void Help(string text)
    {
        if (!ImGui.IsItemHovered()) return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 22f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private void DrawRays()
    {
        feet.CopyOverlay(rays);
        var list = ImGui.GetForegroundDrawList();
        foreach (var (at, hit, model) in rays)
        {
            Dot(at, hit, 0xFF00FFFF);
            Dot(at, model, 0xFF00FF00);
        }

        void Dot(Vector3 at, float y, uint colour)
        {
            if (float.IsFinite(y) && Gui.WorldToScreen(new Vector3(at.X, y, at.Z), out var p)) list.AddCircleFilled(p, 4f, colour);
        }
    }

    public void Dispose()
    {
        Framework.Update -= Update;
        Pi.UiBuilder.Draw -= Draw;
        Pi.UiBuilder.OpenConfigUi -= Open;
        Pi.UiBuilder.OpenMainUi -= Open;
        Commands.RemoveHandler("/footik");
        feet.Dispose();
        world.Stop();
        body.Release();
    }
}
