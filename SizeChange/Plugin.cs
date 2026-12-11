using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Lumina.Extensions;
using Lumina.Excel.Sheets;
using SizeChange.Windows;
using Vector3 = FFXIVClientStructs.FFXIV.Common.Math.Vector3;

namespace SizeChange;

enum SCActorGroup
{
    Self,
    Player,
    Monster,
}

struct SCCharacterState
{
    public nint ActorAddress;
    public SCActorGroup ActorGroup;
    public CharacterTransformBaseline Transform;
    public float PlayerScale;
    public float PreviousScale;
    public float ObservedScale;
    public float SelfRootHeightOffset;
    public float PreviousHealth;
    public float GrowthMultiplier;
    public float PendingGrowth;
    public PendingGrowthPermissions PendingLimits;
    public float PendingDamageRatio;
    public AetherGrowthState Aether;
    public EmoteGrowthAllowance EmoteAllowance;
    public DigestionReserve Digestion;
    public int NearbyAetherSources;
    public int NearbyDrainSources;
    public GrowthAfterglow Afterglow;
    public bool AfterglowActive;
    public List<SizeDrainSources.Hit>? DrainHits;
    public RandomDrainContributors? DrainContributors;
    public SizeDrainSettings? ActiveDrainMode;
    public List<AetherSources.Hit>? AetherHits;
    public float AccumulatorRemainingSeconds;
    public GrowthAccumulatorPacing AccumulatorPacing;
    public GrowthVisualScale GrowthVisual;
    public GrowthBridge Bridge;
    public bool HasPreviousHealth;
    public bool WasPreviewing;
    public float BaseDrawOffsetY;
    public float LastAppliedDrawOffsetY;
    public bool HasDrawOffset;
    public long LastDeltaGrowthSoundTick;
    public long LastDeltaGrowthVfxTick;
    public long LastDeltaGrowthAnimationTick;
    public long LastGrowthReleaseTick;
    public float LastGrowthReleaseIntervalSeconds;
    public ulong GrowthReleaseCount;
    public GrowthChainScheduler? GrowthChains;
    public uint ChainTerritory;
    public ulong ChainPulseCount;
    public float LastChainRequestedGrowth;
    public float LastChainCreditedGrowth;
    public ulong ExceptionalPulseCount;
}

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IDutyState DutyState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInteropProvider { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;

    private const string CommandName_SizeChange = "/sizechange";
    private const string CommandName_DeltaPulse = "/deltapulse";
    private const string CommandName_Scale = "/scale";
    private const string Parameter_Enable = "enable";
    private const string Parameter_Disable = "disable";
    private const float TrackedActorRefreshIntervalSeconds = 1.0f;

    public Configuration Configuration { get; init; }

    public readonly WindowSystem WindowSystem = new("SizeChange");
    private ConfigWindow ConfigWindow { get; init; }
    private readonly Dictionary<uint, SCCharacterState> CharacterIdToLastScaleMap = new();
    private readonly GrowthAnimationSafety growthAnimationSafety = new();
    internal string? GrowthAnimationError => growthAnimationSafety.Failure;
    internal void RetryGrowthAnimation() => growthAnimationSafety.Retry();
    private readonly Dictionary<nint, uint> vfxActorIdentities = new();
    private readonly Dictionary<nint, nint> vfxActorModels = new();
    private readonly Dictionary<string, uint> TrackedPlayerEntityIds =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<uint> TrackedMonsterEntityIds = new();
    private readonly SessionScaleBaselines sessionScales = new();
    private readonly SessionHeightBaselines sessionHeights = new();
    private readonly AetherSources aetherSources = new();
    private readonly SizeDrainSources drainSources = new();
    private readonly PulseSoundPlayer pulseSounds = new(() => new HeartbeatScdVoice());
    private uint pulseSoundTerritory;
    private readonly AetherSoundPlayer aetherSound = new(() => new HeartbeatScdVoice());
    private readonly GrowthPreview selfPreview = new();
    private readonly GrowthPreview playerPreview = new();
    private readonly GrowthPreview monsterPreview = new();
    internal GrowthPreview GetPreview(SCActorGroup group) => group switch
    {
        SCActorGroup.Self => selfPreview,
        SCActorGroup.Player => playerPreview,
        SCActorGroup.Monster => monsterPreview,
        _ => throw new ArgumentOutOfRangeException(nameof(group)),
    };

    private readonly ImmediateGrowth immediateGrowth = new();
    private readonly ChatGrowthObserver chatGrowth;
    private readonly ChatGrowthCooldown[] chatCooldowns = { new(), new(), new() };
    private uint chatTerritory;
    internal string ChatGrowthStatus { get; private set; } = "Off";
    private readonly EmoteGrowthTracker emoteGrowth = new();
    private readonly ReceivedEmoteObserver receivedEmotes;
    private readonly Dictionary<EmoteGrowthTracker.Actor, (uint Emote, ulong Target)> receivedEmoteTargets = new();
    private readonly HashSet<EmoteGrowthTracker.Actor> seenEmoteSources = new();
    private uint emoteTerritory;
    internal string ReceivedEmoteStatus => receivedEmotes.Status;
    internal string ReceivedEmoteDetails => receivedEmotes.Details;
    private readonly EmotePlaybackSpeed emoteSpeed = new();
    private bool emoteGrowthFaulted;
    internal string EmoteSpeedStatus => emoteSpeed.Status;
    internal string EmoteSpeedDetails => emoteSpeed.Details;
    internal string EmoteGrowthStatus { get; private set; } = "Off";
    internal string LastGrowthEmote { get; private set; } = string.Empty;
    internal void RetryEmoteGrowth() { emoteGrowth.Clear(); emoteGrowthFaulted = false; emoteSpeed.Retry(); receivedEmotes.Retry(); }
    private readonly ActionGrowthDeduplication actionDeduplication = new();
    private readonly ActionGrowthDeduplication castDeduplication = new();
    private readonly MonsterAnimationPlayer monsterAnimations = new();
    private readonly Dictionary<string, MonsterAnimationSlot?> monsterAnimationTests = new();
    internal void QueueMonsterAnimationTest(string filter, MonsterAnimationSlot? slot)
    {
        monsterAnimationTests[filter] = slot == null ? null : new() { Path = slot.Path, DurationSeconds = slot.DurationSeconds, IsIdle = slot.IsIdle };
        InvalidateTrackedActorCaches();
    }
    internal string MonsterAnimationStatus(string filter)
    {
        foreach (var obj in ObjectTable)
            if (obj is IBattleNpc && obj.Name.TextValue.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return monsterAnimations.Status(obj.EntityId);
        return "No matching monster nearby";
    }
    internal ActionGrowthObserver ActionObserver { get; }
    internal PeriodicGrowthObserver PeriodicObserver { get; }
    private uint actionTerritory = uint.MaxValue;
    private bool disposed;
    private readonly GrowthSoundPlayer GrowthSoundPlayer;
    internal readonly HeartbeatSoundPlayer HeartbeatSound = new(new HeartbeatScdVoice(), new HeartbeatScdVoice(), new HeartbeatScdVoice());
    private readonly GrowthVfxPlayer GrowthVfxPlayer;
    internal BoneHeartbeatPlayer BoneHeartbeat { get; }
    internal LightlessBlendSync OutgoingBlendSync { get; }
    internal SelfWeaponFollow WeaponFollow { get; }
    internal PlayerProfileHeightCompatibility PlayerProfileHeight { get; }
    internal AddedPlayerEffects PlayerEffects { get; }
    private bool drainInDuty;
    private bool drainTransition;
    private uint drainTerritory = uint.MaxValue;
    private bool drainTerritoryIsDuty;
    private float TrackedActorRefreshElapsed = TrackedActorRefreshIntervalSeconds;
    private bool TrackedActorRefreshRequested = true;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (Configuration.Migrate())
        {
            Configuration.Save();
        }

        GrowthSoundPlayer = new GrowthSoundPlayer();
        GrowthVfxPlayer = new GrowthVfxPlayer(
            (address, id) => vfxActorIdentities.TryGetValue(address, out var current) && current == id,
            address => vfxActorModels.TryGetValue(address, out var model) ? model : 0,
            message => Log.Debug("VFX: {Event}", message));
        BoneHeartbeat = new BoneHeartbeatPlayer(new CustomizeHeartbeatApi(PluginInterface));
        OutgoingBlendSync = new(PluginInterface.AssemblyLocation.FullName,
            message => Log.Warning("Outgoing blend sync: {Message}", message));
        WeaponFollow = new(PluginInterface.AssemblyLocation.FullName,
            message => Log.Warning("Weapon follow: {Message}", message),
            new WeaponFollowTargets(EnumerateWeaponActors, key => new SelfWeaponFollowNative(
                () => WeaponProfileEnabled(key.Self),
                () => key.Self ? Configuration.SelfWeaponFollow : Configuration.PlayerWeaponFollow,
                () => ResolveWeaponActor(key))));
        PlayerEffects = new(() => Configuration.PlayerBoneHeartbeat, () => Configuration.PlayerProfileHeight.Offset,
            new CustomizeHeartbeatApi(PluginInterface), () => Configuration.PlayerProfileHeight.FollowIncomingAppearance);
        PlayerProfileHeight = new PlayerProfileHeightCompatibility(
            () => Configuration.PlayerProfileHeight,
            ResolveHeightActor,
            actor => Configuration.Enable && Configuration.AffectPlayers && !ClientState.IsPvP && ClientState.IsLoggedIn &&
                Configuration.TrackedPlayerNames.Exists(n => string.Equals(n, actor.Name, StringComparison.OrdinalIgnoreCase)),
            PluginInterface, message => Log.Warning("Player profile: {Message}", message), PlayerEffects.Build);

        ActionObserver = new(GameInteropProvider, message => Log.Warning("Action growth: {Message}", message));
        PeriodicObserver = new(GameInteropProvider, message => Log.Warning("Periodic growth: {Message}", message));
        receivedEmotes = new(GameInteropProvider);
        chatGrowth = new(Chat);
        ConfigWindow = new ConfigWindow(this);
        WindowSystem.AddWindow(ConfigWindow);

        CommandManager.AddHandler(CommandName_SizeChange, new CommandInfo(OnCommand)
        {
            HelpMessage = "opens the SizeChange config window"
        });

        CommandManager.AddHandler(CommandName_Scale, new CommandInfo(OnCommand)
        {
            HelpMessage = "sets character's scale"
        });

        CommandManager.AddHandler(CommandName_DeltaPulse, new CommandInfo(OnDeltaPulse)
        { HelpMessage = "Pulse: /deltapulse 0.1 [<t>]. Growth switch: /deltapulse enable|disable profile self|others|monsters." });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleConfigUi;
        Framework.Update += OnFrameworkUpdate;
    }

    public unsafe void Dispose()
    {
        disposed = true;
        Framework.Update -= OnFrameworkUpdate;
        OutgoingBlendSync.Dispose();
        WeaponFollow.Dispose();
        ActionObserver.Dispose();
        PeriodicObserver.Dispose();
        receivedEmotes.Dispose();
        chatGrowth.Dispose();
        receivedEmoteTargets.Clear();
        emoteGrowth.Clear();
        emoteSpeed.BeginFrame(ClientState.IsLoggedIn && !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51], ClientState.TerritoryType);
        emoteSpeed.Dispose();
        monsterAnimations.Dispose();
        immediateGrowth.Clear();
        PlayerProfileHeight.Dispose();
        PlayerEffects.Dispose();
        HeartbeatSound.Dispose();
        aetherSound.Dispose();
        pulseSounds.Dispose();
        BoneHeartbeat.Dispose();
        RestoreCharacterTransforms();
        GrowthVfxPlayer.Dispose();
        GrowthSoundPlayer.Dispose();

        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleConfigUi;

        WindowSystem.RemoveAllWindows();
        ConfigWindow.Dispose();

        CommandManager.RemoveHandler(CommandName_SizeChange);
        CommandManager.RemoveHandler(CommandName_Scale);
        CommandManager.RemoveHandler(CommandName_DeltaPulse);
    }

    internal unsafe void ImportProfile(ProfileSettingsFile imported, SCActorGroup group)
    {
        var previous = ProfileSettingsFile.Capture(Configuration, group);
        imported.Apply(Configuration, group);
        try { PluginInterface.SavePluginConfig(Configuration); }
        catch { previous.Apply(Configuration, group); throw; }
        GetPreview(group).Enabled = false;
        chatCooldowns[(int)group].Clear();
        foreach (var pair in new List<KeyValuePair<uint, SCCharacterState>>(CharacterIdToLastScaleMap))
        {
            if (pair.Value.ActorGroup != group) continue;
            var obj = ObjectTable.SearchByEntityId(pair.Key);
            var state = pair.Value;
            if (obj is IBattleChara && obj.Address == state.ActorAddress)
                RestoreOwnedTransforms((Character*)obj.Address, ref state);
            GrowthVfxPlayer.ClearActorEffects(state.ActorAddress);
            CharacterIdToLastScaleMap.Remove(pair.Key);
        }
        if (group == SCActorGroup.Self) { OutgoingBlendSync.ClearSnapshot(); BoneHeartbeat.Retry(); HeartbeatSound.Dispose(); }
        if (group == SCActorGroup.Player) { PlayerEffects.Dispose(); PlayerProfileHeight.Retry(); }
        // Proximity sources are shared; the next frame reconciles their ownership.
        TrackedActorRefreshRequested = true;
    }

    private unsafe void RestoreCharacterTransforms()
    {
        foreach (var stateEntry in CharacterIdToLastScaleMap)
        {
            var gameObject = ObjectTable.SearchByEntityId(stateEntry.Key);
            if (gameObject is not IBattleChara ||
                gameObject.Address != stateEntry.Value.ActorAddress)
            {
                continue;
            }

            var actor = (Character*)gameObject.Address;
            var state = stateEntry.Value;
            RestoreOwnedTransforms(actor, ref state);

        }
    }

    private unsafe void OnCommand(string command, string args)
    {
        if (command == CommandName_SizeChange)
        {
            if (args == string.Empty)
            {
                ConfigWindow.Toggle();
            }
            else if (args == Parameter_Enable)
            {
                Configuration.Enable = true;
                Configuration.Save();
            }
            else if (args == Parameter_Disable)
            {
                Configuration.Enable = false;
                Configuration.Save();
            }
        }

        if (command == CommandName_Scale && float.TryParse(args, out float scale))
        {
            var player = ObjectTable.LocalPlayer;
            if (player != null)
            {
                UpdateScale((Character*)player.Address, scale);
            }
        }
    }

    private void OnDeltaPulse(string command, string args)
    {
        if (ImmediateGrowth.ParseProfileCommand(args, out var profile, out bool enabled))
        {
            _ = Framework.RunOnFrameworkThread(() =>
            {
                if (disposed) return;
                var (settings, name) = profile switch
                {
                    DeltaPulseProfile.Self => (Configuration.SelfSettings, "Self"),
                    DeltaPulseProfile.Others => (Configuration.PlayerSettings, "Added Players"),
                    _ => (Configuration.MonsterSettings, "Monsters"),
                };
                // Match the Growth From Delta checkbox, including its exclusive mode.
                // Configuration changes are safe even while logged out or loading.
                if (settings.GrowthFromDelta != enabled || (enabled && settings.GrowFromDamage))
                {
                    settings.GrowthFromDelta = enabled;
                    if (enabled) settings.GrowFromDamage = false;
                    Configuration.Save();
                }
                Chat.Print($"Delta Suite: {name} delta growth {(enabled ? "enabled" : "disabled")}.");
            });
            return;
        }
        if (!ImmediateGrowth.ParseCommand(args, out float amount, out bool useTarget))
        { Chat.PrintError("Delta Suite: use /deltapulse <positive decimal> [<t>] (maximum 10000), or /deltapulse enable|disable profile self|others|monsters."); return; }
        _ = Framework.RunOnFrameworkThread(() =>
        {
            if (disposed) return;
            if (!Configuration.Enable || !ClientState.IsLoggedIn || ClientState.IsPvP ||
                Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51])
            { Chat.PrintError("Delta Suite: enable the plugin and use this outside PvP/loading."); return; }
            var selected = useTarget ? TargetManager.Target : ObjectTable.LocalPlayer;
            if (selected == null)
            { Chat.PrintError(useTarget ? "Delta Suite: select a target first." : "Delta Suite: your character is unavailable."); return; }
            if (!TryGetGrowthRecipient(selected, out var recipient, out var settings) || !settings.GrowthFromDelta)
            {
                Chat.PrintError(useTarget
                    ? "Delta Suite: target must be alive and match an enabled Self, Added Players, or Monsters delta-growth profile."
                    : "Delta Suite: enable Self delta growth on a living character.");
                return;
            }
            immediateGrowth.Add(recipient.EntityId, recipient.Address, amount);
        });
    }

    private void ReadActionGrowth(bool allowed)
    {
        uint territory = ClientState.TerritoryType;
        if (actionTerritory != territory || !allowed)
        { actionDeduplication.Clear(); castDeduplication.Clear(); immediateGrowth.Clear(); actionTerritory = territory; }
        bool enabled = Configuration.SelfSettings.ActionGrowth.Enabled || Configuration.PlayerSettings.ActionGrowth.Enabled || Configuration.MonsterSettings.ActionGrowth.Enabled;
        ActionObserver.Tick(allowed && enabled, territory);
        while (ActionObserver.TryRead(out var action))
        {
            if (!allowed || action.Territory != territory) continue;
            long now = Environment.TickCount64;
            string name = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(action.ActionId)?.Name.ExtractText() ?? string.Empty;
            if (actionDeduplication.Accept(action, now))
                QueueActionGrowth(ObjectTable.SearchById(action.Target), name, action.ActionId, ActionGrowthTrigger.ReceivingEffect);
            // Target-independent key: an AoE gives its caster one contribution.
            if (castDeduplication.Accept(action, now, casterOnly: true))
                QueueActionGrowth(ObjectTable.SearchByEntityId(action.Caster), name, action.ActionId, ActionGrowthTrigger.SuccessfulUse);
        }
    }

    private void ReadPeriodicGrowth(bool allowed)
    {
        bool enabled = Configuration.SelfSettings.ActionGrowth.GrowthPerTick() > 0 ||
            Configuration.PlayerSettings.ActionGrowth.GrowthPerTick() > 0 || Configuration.MonsterSettings.ActionGrowth.GrowthPerTick() > 0;
        PeriodicObserver.Tick(allowed && enabled, ClientState.TerritoryType);
        while (PeriodicObserver.TryRead(out var tick))
        {
            if (!allowed) continue;
            QueueActionGrowth(ObjectTable.SearchByEntityId(tick.Target),
                tick.Healing ? "Healing tick" : "Damage tick", 0, ActionGrowthTrigger.OverTime);
        }
    }

    private void ReadChatGrowth(bool allowed)
    {
        var local = ObjectTable.LocalPlayer;
        allowed &= local != null;
        uint territory = ClientState.TerritoryType;
        GrowthSettings[] profiles = { Configuration.SelfSettings, Configuration.PlayerSettings, Configuration.MonsterSettings };
        bool enabled = allowed && Array.Exists(profiles, p => p.GrowthFromDelta && p.ChatGrowth.Enabled);
        chatGrowth.Context(enabled, territory, local?.Name.TextValue ?? string.Empty, local?.HomeWorld.RowId ?? 0);
        if (!enabled || territory != chatTerritory)
            foreach (var cooldown in chatCooldowns) cooldown.Clear();
        chatTerritory = territory;
        for (int i = 0; i < profiles.Length; i++)
            if (!profiles[i].ChatGrowth.Enabled || !profiles[i].GrowthFromDelta) chatCooldowns[i].Clear();
        ChatGrowthStatus = !enabled ? "Off" : chatGrowth.Error is { } error ? "Chat unavailable: " + error : "Listening";
        while (chatGrowth.TryRead(out var message))
        {
            var amounts = new float[3];
            var applied = new bool[3];
            for (int i = 0; i < profiles.Length; i++)
            {
                var config = profiles[i].ChatGrowth;
                if (profiles[i].GrowthFromDelta && config.Accepts(message.Channel, message.LocalSpeaker) &&
                    chatCooldowns[i].Ready(message.ReceivedAt, config.CooldownSeconds))
                    amounts[i] = config.GrowthFor(message.Text);
            }
            if (!Array.Exists(amounts, amount => amount > 0)) continue;
            foreach (var obj in ObjectTable)
            {
                if (!TryGetGrowthRecipient(obj, out var actor, out var profile)) continue;
                int group = ReferenceEquals(profile, Configuration.SelfSettings) ? 0 : ReferenceEquals(profile, Configuration.PlayerSettings) ? 1 : 2;
                if (amounts[group] <= 0) continue;
                immediateGrowth.Add(actor.EntityId, actor.Address, amounts[group], profile.ChatGrowth.BypassSizeLimit);
                applied[group] = true;
            }
            for (int i = 0; i < applied.Length; i++)
                if (applied[i]) chatCooldowns[i].Accept(message.ReceivedAt);
        }
    }

    private void QueueActionGrowth(IGameObject? obj, string name, uint actionId, ActionGrowthTrigger trigger)
    {
        if (!TryGetGrowthRecipient(obj, out var recipient, out var settings)) return;
        if (!settings.GrowthFromDelta || !settings.ActionGrowth.Enabled) return;
        float growth = settings.ActionGrowth.GrowthFor(name, trigger);
        if (trigger == ActionGrowthTrigger.OverTime)
            PeriodicObserver.LastTick = $"{name} → {recipient.Name.TextValue}";
        else ActionObserver.LastAction = $"{name} ({actionId}) [{trigger}] → {recipient.Name.TextValue}";
        if (growth > 0) immediateGrowth.Add(recipient.EntityId, recipient.Address, growth);
    }

    private bool TryGetGrowthRecipient(IGameObject? obj, out IBattleChara recipient, out GrowthSettings settings)
    {
        recipient = null!; settings = null!;
        if (obj is not IBattleChara actor || actor.Address == 0 || actor.CurrentHp <= 0) return false;
        if (actor.Address == ObjectTable.LocalPlayer?.Address)
        { if (!Configuration.AffectSelf) return false; settings = Configuration.SelfSettings; }
        else if (actor is IPlayerCharacter player && Configuration.AffectPlayers &&
            Configuration.TrackedPlayerNames.Exists(n => string.Equals(n, GetPlayerIdentity(player), StringComparison.OrdinalIgnoreCase))) settings = Configuration.PlayerSettings;
        else if (actor is IBattleNpc && Configuration.IsMonsterTracked(actor.Name.TextValue)) settings = Configuration.MonsterSettings;
        else return false;
        recipient = actor; return true;
    }

    private unsafe void ReadEmoteGrowth(bool allowed)
    {
        bool enabled = allowed && !emoteGrowthFaulted &&
            (Configuration.SelfSettings.EmoteGrowth.Enabled || Configuration.PlayerSettings.EmoteGrowth.Enabled || Configuration.MonsterSettings.EmoteGrowth.Enabled);
        emoteSpeed.BeginFrame(ClientState.IsLoggedIn && !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51], ClientState.TerritoryType);
        static bool HasReceived(GrowthSettings s) => s.EmoteGrowth.Enabled &&
            s.EmoteGrowth.Rules.Exists(r => r.Trigger == EmoteGrowthTrigger.Received && r.Growth > 0f);
        bool wantsReceived = enabled && (HasReceived(Configuration.SelfSettings) ||
            HasReceived(Configuration.PlayerSettings) || HasReceived(Configuration.MonsterSettings));
        receivedEmotes.Tick(wantsReceived, ClientState.TerritoryType);
        if (!wantsReceived || emoteTerritory != ClientState.TerritoryType)
        { receivedEmoteTargets.Clear(); emoteTerritory = ClientState.TerritoryType; }
        seenEmoteSources.Clear();
        emoteGrowth.BeginFrame(enabled, ClientState.TerritoryType, Environment.TickCount64);
        if (!enabled) { emoteSpeed.EndFrame(); if (!emoteGrowthFaulted) EmoteGrowthStatus = "Off"; return; }
        try
        {
            EmoteGrowthStatus = "Watching emotes";
            // Consume every event before sampling animations. Same-emote spam can
            // produce several notifications in one frame; none are time-deduplicated.
            while (receivedEmotes.TryRead(out var incoming))
            {
                if (ObjectTable.SearchByEntityId(incoming.Source) is not IBattleChara performer ||
                    performer.Address == 0 || performer.CurrentHp <= 0) continue;
                var sourceActor = (Character*)performer.Address;
                if (sourceActor->DrawObject == null) continue;
                var sourceIdentity = new EmoteGrowthTracker.Actor(performer.EntityId, performer.Address, (nint)sourceActor->DrawObject);
                // Log-only spam is a real received use, but must not retarget a
                // different animation which the performer still has looping.
                if (!incoming.LogOnly) receivedEmoteTargets[sourceIdentity] = (incoming.Emote, incoming.Target);
                if (incoming.Target != 0 && incoming.Target != 0xE0000000)
                    ApplyEmoteGrowth(sourceIdentity, ObjectTable.SearchById(incoming.Target), incoming.Emote,
                        EmoteGrowthTrigger.Received, started: true);
            }
            foreach (var obj in ObjectTable)
            {
                if (obj is not IBattleChara source || source.Address == 0 || source.CurrentHp <= 0) continue;
                var actor = (Character*)source.Address;
                if (actor->DrawObject == null) continue;
                // IsEmoting is defined by the client as EmoteId != 0. Read only
                // the current live controller; never infer emotes from chat or
                // from an action-timeline animation played by our own feedback.
                uint emote = actor->EmoteController.EmoteId;
                if (TryGetGrowthRecipient(source, out _, out var poseSettings))
                    emoteSpeed.Tick(actor, poseSettings.EmoteGrowth.PoseFor(emote));
                if (emote == 0) continue;
                var identity = new EmoteGrowthTracker.Actor(source.EntityId, source.Address, (nint)actor->DrawObject);
                seenEmoteSources.Add(identity);
                ApplyEmoteGrowth(identity, source, emote, EmoteGrowthTrigger.Used);
                ulong target = actor->EmoteController.Target.Id;
                if (receivedEmoteTargets.TryGetValue(identity, out var directed))
                {
                    if (directed.Emote == emote) target = directed.Target;
                    else receivedEmoteTargets.Remove(identity);
                }
                if (target != 0 && target != 0xE0000000)
                    ApplyEmoteGrowth(identity, ObjectTable.SearchById(target), emote, EmoteGrowthTrigger.Received);
            }
        }
        finally
        {
            foreach (var source in new List<EmoteGrowthTracker.Actor>(receivedEmoteTargets.Keys))
                if (!seenEmoteSources.Contains(source)) receivedEmoteTargets.Remove(source);
            emoteGrowth.EndFrame(); emoteSpeed.EndFrame();
        }
    }

    private unsafe void ApplyEmoteGrowth(EmoteGrowthTracker.Actor source, IGameObject? obj, uint emote, EmoteGrowthTrigger trigger, bool started = false)
    {
        if (!TryGetGrowthRecipient(obj, out var recipient, out var settings) || !settings.GrowthFromDelta) return;
        var rule = settings.EmoteGrowth.Match(emote, trigger);
        if (rule == null) return;
        var actor = (Character*)recipient.Address;
        var identity = new EmoteGrowthTracker.Actor(recipient.EntityId, recipient.Address, (nint)actor->DrawObject);
        float amount = started ? emoteGrowth.Started(source, identity, emote, rule) :
            emoteGrowth.Observe(source, identity, emote, rule,
                eventStarts: trigger == EmoteGrowthTrigger.Received && receivedEmotes.Listening);
        if (amount <= 0) return;
        immediateGrowth.Add(recipient.EntityId, recipient.Address, amount, rule.BypassSizeLimit);
        string name = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>().GetRowOrDefault(emote)?.Name.ExtractText() ?? emote.ToString();
        LastGrowthEmote = $"{name} [{trigger}] → {recipient.Name.TextValue} (+{amount:0.###}x)";
    }

    private unsafe void UpdateScale(Character* actor, float scale)
    {
        SCCharacterState charState;
        if (TryGetCharacterState(actor, out var existingState))
        {
            charState = existingState;
        }
        else
        {
            charState = new SCCharacterState
            {
                ActorAddress = (nint)actor,
                ActorGroup = SCActorGroup.Self,
                GrowthMultiplier = 1.0f
            };
        }

        var draw = (CharacterBase*)actor->DrawObject;
        if (draw == null) return;

        if (!TryBindTransforms(actor, draw, out charState.Transform)) return;
        sessionScales.SetExplicitReference(HeightKey(actor), scale);
        if (!TryBindTransforms(actor, draw, out charState.Transform)) return;
        charState.PlayerScale = charState.Transform.Y.Baseline;
        charState.PreviousScale = charState.ObservedScale = draw->Scale.Y;
        charState.GrowthVisual = default;
        CharacterIdToLastScaleMap[actor->EntityId] = charState;
    }

    private unsafe bool TryBindTransforms(Character* actor, CharacterBase* draw, out CharacterTransformBaseline result)
    {
        result = default;
        var observed = new ScaleBaseline(draw->Scale.X, draw->Scale.Y, draw->Scale.Z, actor->Scale);
        if (!observed.Valid || !sessionScales.TryGetOrCapture(HeightKey(actor), observed, out var baseline)) return false;
        result = new CharacterTransformBaseline
        {
            Ready = true, DrawAddress = (nint)draw,
            X = OwnedTransformValue.Rebind(baseline.X, observed.X),
            Y = OwnedTransformValue.Rebind(baseline.Y, observed.Y),
            Z = OwnedTransformValue.Rebind(baseline.Z, observed.Z),
            ActorScale = OwnedTransformValue.Rebind(baseline.Actor, observed.Actor),
            Height = sessionHeights.ForModel(HeightKey(actor), (nint)draw, actor->GameObject.DrawOffset.Y),
        };
        return true;
    }

    private PlayerProfileHeightHook.Actor? ResolveHeightActor(ushort index)
    {
        // Never inspect game objects from a foreign IPC thread.
        if (!Framework.IsInFrameworkUpdateThread || !ClientState.IsLoggedIn) return null;
        var obj = ObjectTable[index];
        if (obj is not IPlayerCharacter player || player.Address == ObjectTable.LocalPlayer?.Address) return null;
        return new(index, player.Address, player.EntityId, GetPlayerIdentity(player));
    }

    private void UpdateDrainLocation()
    {
        drainTransition = !ClientState.IsLoggedIn || Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51];
        if (drainTerritory != ClientState.TerritoryType)
        {
            drainTerritory = ClientState.TerritoryType;
            drainTerritoryIsDuty = DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(drainTerritory)?.ContentFinderCondition.RowId > 0;
            // No contributor lease or exposure may cross a territory boundary.
            foreach (var key in new List<uint>(CharacterIdToLastScaleMap.Keys))
            {
                var state = CharacterIdToLastScaleMap[key];
                state.DrainContributors?.Clear(); state.DrainHits?.Clear(); state.NearbyDrainSources = 0;
                CharacterIdToLastScaleMap[key] = state;
            }
            GrowthVfxPlayer.ClearSizeDrainEffects();
        }
        drainInDuty = SizeDrainLocation.IsDuty(
            Condition[ConditionFlag.BoundByDuty] || Condition[ConditionFlag.BoundByDuty56] || Condition[ConditionFlag.BoundByDuty95],
            DutyState.ContentFinderCondition.RowId, drainTerritoryIsDuty);
        foreach (var key in new List<uint>(CharacterIdToLastScaleMap.Keys))
        {
            var state = CharacterIdToLastScaleMap[key];
            if (!SizeDrainLocation.Blocked(GetSettings(state.ActorGroup).SizeDrain, drainInDuty, drainTransition)) continue;
            state.DrainContributors?.Clear(); state.DrainHits?.Clear(); state.NearbyDrainSources = 0;
            CharacterIdToLastScaleMap[key] = state;
        }
        if (drainTransition) { drainSources.BeginFrame(); GrowthVfxPlayer.ClearSizeDrainEffects(); }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        bool completed = false;
        PlayerEffects.BeginFrame();
        monsterAnimations.BeginFrame();
        try { OnFrameworkUpdateCore(framework); completed = true; }
        finally
        {
            UpdatePulseSounds(completed);
            UpdateOutgoingBlendSync(completed);
            WeaponFollow.Tick(WeaponProfileEnabled(true) || WeaponProfileEnabled(false),
                completed && Configuration.Enable && ClientState.IsLoggedIn && !ClientState.IsPvP &&
                !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51]);
            monsterAnimations.EndFrame();
            immediateGrowth.Clear();
            monsterAnimationTests.Clear();
            PlayerEffects.EndFrame();
            PlayerProfileHeight.Tick();
            PlayerEffects.UpdateSounds(PlayerProfileHeight.IsCaptured);
        }
    }

    private bool WeaponProfileEnabled(bool self) => Configuration.Enable && (self
        ? Configuration.AffectSelf && Configuration.SelfWeaponFollow.Enabled
        : Configuration.AffectPlayers && Configuration.PlayerWeaponFollow.Enabled);

    private IEnumerable<WeaponFollowTargets.Key> EnumerateWeaponActors()
    {
        if (!ClientState.IsLoggedIn || ClientState.IsPvP || ClientState.IsGPosing ||
            Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51]) yield break;
        var local = ObjectTable.LocalPlayer;
        if (local == null) yield break;
        if (WeaponProfileEnabled(true))
            yield return new(local.ObjectIndex, local.Address, local.EntityId, ClientState.TerritoryType, true);
        if (!WeaponProfileEnabled(false) || Configuration.TrackedPlayerNames.Count == 0) yield break;
        var names = new HashSet<string>(Configuration.TrackedPlayerNames, StringComparer.OrdinalIgnoreCase);
        foreach (var obj in ObjectTable)
            if (obj is IPlayerCharacter player && player.Address != local.Address &&
                player.EntityId != 0 && player.EntityId != 0xE0000000 && names.Contains(GetPlayerIdentity(player)))
                yield return new(player.ObjectIndex, player.Address, player.EntityId, ClientState.TerritoryType, false);
    }

    private IPlayerCharacter? ResolveWeaponActor(WeaponFollowTargets.Key key)
    {
        if (!ClientState.IsLoggedIn || ClientState.TerritoryType != key.Territory ||
            Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51]) return null;
        var player = ObjectTable[key.Index] as IPlayerCharacter;
        if (ObjectTable.LocalPlayer == null) return null;
        if (player == null || player.Address != key.Address || player.EntityId != key.Entity ||
            (player.Address == ObjectTable.LocalPlayer?.Address) != key.Self) return null;
        return player;
    }

    private void UpdateOutgoingBlendSync(bool completed)
    {
        var self = ObjectTable.LocalPlayer;
        bool allowed = completed && Configuration.Enable && Configuration.AffectSelf &&
            Configuration.SelfBoneHeartbeat.Blend.Enabled && ClientState.IsLoggedIn && !ClientState.IsPvP &&
            !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51] &&
            self != null && self.CurrentHp > 0;
        var actor = allowed ? new OutgoingBlendSnapshot.Actor(self!.Address, self.EntityId, ClientState.TerritoryType)
            : (OutgoingBlendSnapshot.Actor?)null;
        string? frame = allowed ? BoneHeartbeat.AppliedBlendFrame(self!.Address, self.EntityId) : null;
        OutgoingBlendSync.Tick(Configuration.SelfProfileSync.Enabled, actor, frame);
    }

    private unsafe void OnFrameworkUpdateCore(IFramework framework)
    {
        UpdateDrainLocation();
        try
        {
            ReadActionGrowth(Configuration.Enable && ClientState.IsLoggedIn && !ClientState.IsPvP &&
                !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51]);
        }
        catch (Exception ex) { ActionObserver.Fail(ex); }
        try
        {
            ReadPeriodicGrowth(Configuration.Enable && ClientState.IsLoggedIn && !ClientState.IsPvP &&
                !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51]);
        }
        catch (Exception ex) { PeriodicObserver.Fail(ex); }
        try
        {
            ReadChatGrowth(Configuration.Enable && ClientState.IsLoggedIn && !ClientState.IsPvP &&
                !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51]);
        }
        catch (Exception ex) { ChatGrowthStatus = "Chat unavailable: " + ex.GetBaseException().Message; }
        try
        {
            ReadEmoteGrowth(Configuration.Enable && ClientState.IsLoggedIn && !ClientState.IsPvP &&
                !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51]);
        }
        catch (Exception ex)
        {
            emoteGrowth.Clear(); emoteGrowthFaulted = true;
            EmoteGrowthStatus = "Unavailable: " + ex.GetBaseException().Message;
            Log.Warning(ex, "Emote growth paused");
        }
        vfxActorIdentities.Clear();
        vfxActorModels.Clear();
        if (ClientState.IsLoggedIn && !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51])
            foreach (var obj in ObjectTable)
                if (obj.Address != 0)
                {
                    vfxActorIdentities[obj.Address] = obj.EntityId;
                    var raw = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
                    vfxActorModels[obj.Address] = (nint)raw->DrawObject;
                }
        aetherSources.Refresh(ObjectTable, DataManager, ClientState.IsLoggedIn && !ClientState.IsPvP && Configuration.Enable && ObjectTable.LocalPlayer is { CurrentHp: > 0 } &&
            !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51] &&
            (Configuration.SelfSettings.AetherProximityGrowth || Configuration.PlayerSettings.AetherProximityGrowth || Configuration.MonsterSettings.AetherProximityGrowth));
        foreach (var crystal in aetherSources.Current)
        {
            vfxActorIdentities[crystal.Address] = crystal.EntityId;
            vfxActorModels[crystal.Address] = crystal.ModelAddress;
        }
        GrowthVfxPlayer.BeginProximityFrame();
        aetherSound.BeginFrame((float)Framework.UpdateDelta.TotalSeconds);
        GrowthVfxPlayer.Update();

        if (!ClientState.IsLoggedIn)
        {
            sessionHeights.EndSession();
            sessionScales.EndSession();
            CharacterIdToLastScaleMap.Clear();
        }
        bool globallyDisabled = ClientState.IsPvP || !Configuration.Enable;
        bool inCombat = Condition[ConditionFlag.InCombat];
        var localPlayer = ObjectTable.LocalPlayer;
        if (localPlayer == null || !ClientState.IsLoggedIn)
        {
            GrowthVfxPlayer.EndProximityFrame(true);
            aetherSound.EndFrame();
            selfPreview.Enabled = playerPreview.Enabled = monsterPreview.Enabled = false;
            BoneHeartbeat.Tick(Configuration.SelfBoneHeartbeat, 0, 0, 0,
                false, false, (float)Framework.UpdateDelta.TotalSeconds);
            HeartbeatSound.Tick(Configuration.SelfBoneHeartbeat.Sound, false, false, 0);
            return;
        }

        // Capture Self at the first ready model after login, even if growth is
        // disabled. A transient missing model during redraw does not reset it.
        if (ClientState.IsLoggedIn && ((Character*)localPlayer.Address)->DrawObject != null)
        {
            var loginActor = (Character*)localPlayer.Address;
            var loginDraw = loginActor->DrawObject;
            sessionHeights.GetOrCapture("self", loginActor->GameObject.DrawOffset.Y);
            sessionScales.TryGetOrCapture("self", new ScaleBaseline(loginDraw->Scale.X,
                loginDraw->Scale.Y, loginDraw->Scale.Z, loginActor->Scale), out _);
        }

        float deltaSeconds = (float)Framework.UpdateDelta.TotalSeconds;
        RefreshDrainSources(!globallyDisabled && localPlayer.CurrentHp > 0 &&
            !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51] &&
            (Configuration.SelfSettings.SizeDrain.Enabled || Configuration.PlayerSettings.SizeDrain.Enabled || Configuration.MonsterSettings.SizeDrain.Enabled));
        bool previewAllowed = !globallyDisabled && !inCombat && localPlayer.CurrentHp > 0 &&
            !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51];
        selfPreview.Advance(deltaSeconds, previewAllowed && Configuration.AffectSelf,
            Configuration.SelfSettings.PreviewHitPercent, Configuration.SelfSettings.PreviewHitIntervalSeconds);
        playerPreview.Advance(deltaSeconds, previewAllowed && Configuration.AffectPlayers,
            Configuration.PlayerSettings.PreviewHitPercent, Configuration.PlayerSettings.PreviewHitIntervalSeconds);
        monsterPreview.Advance(deltaSeconds, previewAllowed,
            Configuration.MonsterSettings.PreviewHitPercent, Configuration.MonsterSettings.PreviewHitIntervalSeconds);
        TrackedActorRefreshElapsed += deltaSeconds;
        if (TrackedActorRefreshRequested ||
            TrackedActorRefreshElapsed >= TrackedActorRefreshIntervalSeconds)
        {
            RefreshTrackedActorCaches();
        }

        var processedEntityIds = new HashSet<uint>();
        var localActor = (Character*)localPlayer.Address;
        float scaleBeforeUpdate = localActor->DrawObject != null ? localActor->DrawObject->Scale.Y : 0f;
        ProcessSelectedActor(
            localActor,
            Configuration.AffectSelf,
            SCActorGroup.Self,
            Configuration.SelfSettings,
            globallyDisabled,
            inCombat);
        processedEntityIds.Add(localActor->EntityId);

        bool accumulating = Configuration.SelfSettings.GrowthFromDelta &&
            TryGetCharacterState(localActor, out var heartbeatState) && !heartbeatState.Transform.ScaleConflict &&
            (!Configuration.SelfSettings.OnlyActiveInCombat || inCombat || selfPreview.Enabled || heartbeatState.Aether.InRange || heartbeatState.Aether.PendingGrowth > 0f) &&
            heartbeatState.PendingGrowth > 0f;
        float pendingDamage = TryGetCharacterState(localActor, out var bpmState)
            ? bpmState.PendingDamageRatio : 0f;
        float settledSelfScale = TryGetCharacterState(localActor, out var boneGrowthState)
                ? Configuration.SelfSettings.GrowthFromDelta ? boneGrowthState.GrowthMultiplier
                    : boneGrowthState.PlayerScale > 0f ? boneGrowthState.PreviousScale / boneGrowthState.PlayerScale : 1f
                : 1f;
        BoneHeartbeat.Tick(
            Configuration.SelfBoneHeartbeat,
            localPlayer.ObjectIndex,
            localPlayer.Address,
            localActor->EntityId,
            !globallyDisabled && Configuration.AffectSelf && localActor->Health > 0 &&
                localActor->DrawObject != null && !Condition[ConditionFlag.BetweenAreas] &&
                !Condition[ConditionFlag.BetweenAreas51],
            accumulating || (boneGrowthState.AfterglowActive && !boneGrowthState.Transform.ScaleConflict),
            deltaSeconds,
            accumulating || (TryGetCharacterState(localActor, out var jawState) &&
                (jawState.GrowthVisual.IsPulsing || jawState.PreviousScale > scaleBeforeUpdate + 0.00001f)),
            pendingDamage, Configuration.SelfSettings.MaximumHealthLossRatioPerTrigger,
            settledSelfScale, boneGrowthState.SelfRootHeightOffset,
            Configuration.SelfSettings.Digestion.BoneName,
            Configuration.SelfSettings.Digestion.BoneAddition(boneGrowthState.Digestion.Growth));

        bool soundAvailable = !ClientState.IsPvP && localActor->Health > 0 &&
            !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51];
        HeartbeatSound.Tick(Configuration.SelfBoneHeartbeat.Sound,
            !globallyDisabled && Configuration.AffectSelf && Configuration.SelfBoneHeartbeat.Enabled &&
            BoneHeartbeat.IsPulsing, soundAvailable, deltaSeconds, BoneHeartbeat.Phase, BoneHeartbeat.PhaseGeneration, settledSelfScale);

        foreach (var trackedPlayer in TrackedPlayerEntityIds)
        {
            var gameObject = ObjectTable.SearchByEntityId(trackedPlayer.Value);
            if (gameObject is not IPlayerCharacter playerCharacter ||
                !string.Equals(
                    GetPlayerIdentity(playerCharacter),
                    trackedPlayer.Key,
                    StringComparison.OrdinalIgnoreCase))
            {
                TrackedActorRefreshRequested = true;
                continue;
            }

            var actor = (Character*)playerCharacter.Address;
            float previous = TryGetCharacterState(actor, out var previousPlayerState) ? previousPlayerState.PreviousScale : 0f;
            ProcessSelectedActor(
                actor,
                Configuration.AffectPlayers,
                SCActorGroup.Player,
                Configuration.PlayerSettings,
                globallyDisabled,
                inCombat);
            processedEntityIds.Add(actor->EntityId);
            var identity = new PlayerProfileHeightHook.Actor(playerCharacter.ObjectIndex,
                playerCharacter.Address, playerCharacter.EntityId, GetPlayerIdentity(playerCharacter));
            if (Configuration.PlayerProfileHeight.Includes(identity.Name))
            {
                bool hasState = TryGetCharacterState(actor, out var playerState);
                bool allowed = !globallyDisabled && Configuration.AffectPlayers && actor->Health > 0 && actor->DrawObject != null &&
                    !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51];
                bool accumulatingPlayer = hasState && !playerState.Transform.ScaleConflict && Configuration.PlayerSettings.GrowthFromDelta &&
                    playerState.PendingGrowth > 0;
                float settled = hasState ? Configuration.PlayerSettings.GrowthFromDelta ? playerState.GrowthMultiplier :
                    playerState.PlayerScale > 0 ? playerState.PreviousScale / playerState.PlayerScale : 1f : 1f;
                bool growing = accumulatingPlayer || (hasState && !playerState.Transform.ScaleConflict &&
                    (playerState.GrowthVisual.IsPulsing || playerState.PreviousScale > previous + 0.00001f));
                PlayerEffects.Update(identity, allowed,
                    accumulatingPlayer || (hasState && playerState.AfterglowActive && !playerState.Transform.ScaleConflict), growing,
                    deltaSeconds, hasState ? playerState.PendingDamageRatio : 0f, Configuration.PlayerSettings.MaximumHealthLossRatioPerTrigger,
                    settled, hasState ? playerState.SelfRootHeightOffset : Configuration.PlayerProfileHeight.Offset,
                    Configuration.PlayerSettings.Digestion.BoneName,
                    hasState ? Configuration.PlayerSettings.Digestion.BoneAddition(playerState.Digestion.Growth) : 0f,
                    playerCharacter.Position);
            }
        }

        foreach (uint entityId in TrackedMonsterEntityIds)
        {
            var gameObject = ObjectTable.SearchByEntityId(entityId);
            if (gameObject is not IBattleNpc ||
                !Configuration.IsMonsterTracked(gameObject.Name.TextValue))
            {
                TrackedActorRefreshRequested = true;
                continue;
            }

            var actor = (Character*)gameObject.Address;
            var monsterChoices = Configuration.MonsterAnimationsFor(gameObject.Name.TextValue);
            bool accumulatingMonster = TryGetCharacterState(actor, out var monsterState) &&
                !monsterState.Transform.ScaleConflict && monsterState.PendingGrowth > 0f;
            var monsterSettings = Configuration.MonsterSettings;
            monsterAnimations.Tick(actor, monsterChoices, !globallyDisabled && !drainTransition && actor->Health > 0,
                TryResolveActionTimeline, accumulatingMonster,
                MonsterIdleActivity.Interval(GrowthReleaseTiming.ForSettings(monsterSettings,
                    monsterState.AccumulatorPacing.Delay(monsterSettings.AccumulatorDelaySeconds,
                        monsterSettings.AccumulatorDelayIncreaseSeconds, monsterSettings.AccumulatorMaximumDelaySeconds)).Maximum,
                    monsterSettings.OvershootDuration, 0f),
                monsterSettings.GrowthFromDelta);
            if (!globallyDisabled && !drainTransition)
                foreach (string filter in new List<string>(monsterAnimationTests.Keys))
                    if (gameObject.Name.TextValue.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    {
                        monsterAnimations.Test(actor, monsterAnimationTests[filter], TryResolveActionTimeline);
                        monsterAnimationTests.Remove(filter);
                    }
            ProcessSelectedActor(
                actor,
                true,
                SCActorGroup.Monster,
                Configuration.MonsterSettings,
                globallyDisabled,
                inCombat);
            processedEntityIds.Add(actor->EntityId);
        }

        // Return actors removed from either saved list, and discard state for
        // actors that have despawned or whose entity ID has been reused.
        var previousStates = new List<KeyValuePair<uint, SCCharacterState>>(
            CharacterIdToLastScaleMap);
        foreach (var stateEntry in previousStates)
        {
            if (processedEntityIds.Contains(stateEntry.Key))
            {
                continue;
            }

            var gameObject = ObjectTable.SearchByEntityId(stateEntry.Key);
            if (gameObject is not IBattleChara ||
                gameObject.Address != stateEntry.Value.ActorAddress)
            {
                CharacterIdToLastScaleMap.Remove(stateEntry.Key);
                continue;
            }

            ProcessSelectedActor(
                (Character*)gameObject.Address,
                false,
                stateEntry.Value.ActorGroup,
                GetSettings(stateEntry.Value.ActorGroup),
                globallyDisabled,
                inCombat);
        }
        GrowthVfxPlayer.EndProximityFrame(globallyDisabled || Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51]);
        aetherSound.EndFrame();
    }

    private unsafe void ProcessSelectedActor(
        Character* actor,
        bool isSelected,
        SCActorGroup actorGroup,
        GrowthSettings settings,
        bool globallyDisabled,
        bool inCombat)
    {
        if (actor == null ||
            (!isSelected && !TryGetCharacterState(actor, out _)))
        {
            return;
        }

        var preview = GetPreview(actorGroup);
        bool previewing = isSelected && !globallyDisabled && preview.Enabled && actor->Health > 0;
        bool outOfCombat = GrowthScalingMath.IsOutOfCombat(inCombat, previewing);
        AdjustScale(
            actor,
            actorGroup,
            settings,
            globallyDisabled || !isSelected,
            outOfCombat,
            previewing ? preview : null);

        if (!isSelected)
        {
            RemoveStateAfterReturn(actor);
        }
    }

    // Finds the actor's health and shield value and uses it to adjust the model's scale.
    private unsafe void AdjustScale(
        Character* actor,
        SCActorGroup actorGroup,
        GrowthSettings settings,
        bool disable,
        bool outOfCombat,
        GrowthPreview? preview)
    {
        if (actor == null) return;

        float maxhp = actor->MaxHealth;
        bool aetherWithoutHp = actorGroup == SCActorGroup.Monster && settings.GrowthFromDelta &&
            maxhp <= 0f && !actor->GameObject.IsDead();
        if (maxhp <= 0f && !aetherWithoutHp)
        {
            if (TryGetCharacterState(actor, out var unavailableState))
            {
                RestoreOwnedTransforms(actor, ref unavailableState);
                CharacterIdToLastScaleMap.Remove(actor->EntityId);
            }
            return;
        }
        // Crystal hits are already fractions of maximum HP; HP-less battle NPCs
        // need no real health conversion and must not invent ordinary damage.
        if (aetherWithoutHp) maxhp = 1f;
        float shield = aetherWithoutHp ? 0f : (actor->ShieldValue / 100f) * maxhp;
        float health = aetherWithoutHp ? 1f : actor->Health + shield;
        float hpRatio = preview?.HealthRatio ?? health / maxhp;

        var draw = (CharacterBase*)actor->DrawObject;
        if (draw == null) return;

        float scale = draw->Scale.Y;
        float previousScale = scale;
        SCCharacterState charState;
        if (TryGetCharacterState(actor, out var existingState))
        {
            charState = existingState;
            previousScale = charState.PreviousScale;
        }
        else
        {
            charState = new SCCharacterState
            {
                ActorAddress = (nint)actor,
                ActorGroup = actorGroup,
                // Preserve the scale supplied by the game or another appearance
                // plugin as this actor's individual multiplicative base.
                PlayerScale = scale,
                PreviousScale = scale,
                GrowthMultiplier = 1.0f
            };
        }

        charState.ActorGroup = actorGroup;
        charState.NearbyAetherSources = 0;
        charState.NearbyDrainSources = 0;
        if (disable)
        {
            RestoreOwnedTransforms(actor, ref charState);
            CharacterIdToLastScaleMap.Remove(actor->EntityId);
            return;
        }
        bool aliveForDigestion = actor->Health > 0 || aetherWithoutHp;
        if (!settings.GrowthFromDelta || !aliveForDigestion)
            charState.AccumulatorPacing.Reset();
        if (!settings.GrowthFromDelta || !settings.Digestion.Enabled || !aliveForDigestion)
            charState.Digestion = default;
        bool newTracking = !charState.Transform.Ready;
        if (newTracking || charState.Transform.DrawAddress != (nint)draw)
        {
            if (!TryBindTransforms(actor, draw, out var rebound)) return;
            charState.Transform = rebound;
            charState.PlayerScale = rebound.Y.Baseline;
            // Redraw replaces the model, not logical growth or accumulated damage.
            // New tracking can start from the observed visual size without ever
            // treating it as the session's original dimensions.
            if (newTracking) charState.PreviousScale = previousScale = scale;
        }
        charState.ObservedScale = scale;
        charState.Transform.X.Observe(draw->Scale.X);
        charState.Transform.Y.Observe(draw->Scale.Y);
        charState.Transform.Z.Observe(draw->Scale.Z);
        charState.Transform.ActorScale.Observe(actor->Scale);
        if (charState.Transform.ScaleConflict)
        {
            // Pause only. Never restore to 1x, delete accumulated damage or
            // discard the active pulse merely because an external value changed.
            charState.GrowthChains?.Clear();
            charState.PreviousHealth = health;
            charState.Aether.InRange = false;
            CharacterIdToLastScaleMap[actor->EntityId] = charState;
            return;
        }

        if (charState.WasPreviewing && preview == null)
        {
            // Stop queued fake hits when preview ends. A visible pulse finishes
            // smoothly before normal decay resumes.
            charState.PendingGrowth = charState.Aether.PendingGrowth;
            charState.PendingLimits.KeepProximity();
            charState.PendingDamageRatio = charState.Aether.PendingDamageRatio;
            if (charState.PendingGrowth <= 0f) charState.AccumulatorRemainingSeconds = 0f;
        }
        charState.WasPreviewing = preview != null;

        if (!charState.HasPreviousHealth)
        {
            charState.PreviousHealth = health;
            charState.GrowthMultiplier = Math.Max(1.0f, charState.GrowthMultiplier);
            charState.HasPreviousHealth = true;
        }

        bool releasedGrowth = false;
        bool inactiveForCombat = settings.OnlyActiveInCombat && outOfCombat;
        float growthMultiplierBeforeRelease = charState.GrowthMultiplier;
        float aetherBonusBeforeRelease = charState.Aether.Bonus;
        float emoteBonusBeforeRelease = charState.EmoteAllowance.Bonus;
        float deltaSeconds = (float)Framework.UpdateDelta.TotalSeconds;
        float accumulatorDelay = charState.AccumulatorPacing.Delay(settings.AccumulatorDelaySeconds,
            settings.AccumulatorDelayIncreaseSeconds, settings.AccumulatorMaximumDelaySeconds);
        var position = actor->GameObject.Position;
        charState.AetherHits ??= new List<AetherSources.Hit>();
        var nearbyCrystals = settings.GrowthFromDelta && settings.AetherProximityGrowth && !disable &&
            (actor->Health > 0 || aetherWithoutHp) && settings.MaximumHealthLossRatioPerTrigger > 0f && settings.DeltaGrowthMultiplier > 0f
                ? aetherSources.GetHits(position.X, position.Y, position.Z, settings, charState.AetherHits) : null;
        int aetherCount = nearbyCrystals?.Count ?? 0;
        charState.NearbyAetherSources = aetherCount;
        if (aetherCount > 0)
        {
            aetherSound.Request((nint)actor, actor->EntityId, false, settings.AetherActorSound,
                position.X, position.Y, position.Z);
            foreach (var hit in nearbyCrystals!)
                aetherSound.Request(hit.Crystal.Address, hit.Crystal.EntityId, true, settings.AetherSourceSound,
                    hit.Crystal.Position.X, hit.Crystal.Position.Y, hit.Crystal.Position.Z);
            if (settings.AetherActorVfxEnabled)
                GrowthVfxPlayer.KeepProximity((nint)actor, actor->EntityId, settings.AetherActorVfxPath, false, position);
            if (settings.AetherSourceVfxEnabled)
                foreach (var hit in nearbyCrystals!)
                    GrowthVfxPlayer.KeepProximity(hit.Crystal.Address, hit.Crystal.EntityId,
                        settings.AetherSourceVfxPath, true,
                        new Vector3(hit.Crystal.Position.X, hit.Crystal.Position.Y, hit.Crystal.Position.Z),
                        settings.AetherSourceVfxAttached, settings.AetherSourceVfxHeight);
        }
        charState.DrainHits ??= new List<SizeDrainSources.Hit>();

        var drain = settings.SizeDrain.ForLocation(drainInDuty);
        if (!ReferenceEquals(charState.ActiveDrainMode, drain))
        {
            charState.DrainContributors?.Clear();
            charState.DrainHits.Clear();
            charState.ActiveDrainMode = drain;
        }
        var nearbyTargets = settings.GrowthFromDelta && settings.SizeDrain.Enabled &&
            settings.SizeDrain.AllowsLocation(drainInDuty) && !drainTransition && !disable &&
            (actor->Health > 0 || aetherWithoutHp) && settings.MaximumHealthLossRatioPerTrigger > 0f && settings.DeltaGrowthMultiplier > 0f
            ? drainSources.GetHits((nint)actor, new System.Numerics.Vector3(position.X, position.Y, position.Z),
                drain, charState.DrainHits, charState.GrowthMultiplier) : null;
        charState.DrainContributors ??= new RandomDrainContributors();
        if (nearbyTargets != null)
            charState.DrainContributors.Filter(charState.DrainHits, drain,
                Environment.TickCount64 / 1000.0, Random.Shared.NextDouble);
        else
        {
            charState.DrainContributors.Clear();
            charState.DrainHits.Clear();
        }
        int drainCount = nearbyTargets?.Count ?? 0;
        charState.NearbyDrainSources = drainCount;
        if (drainCount > 0)
        {
            if (drain.ReceiverVfxEnabled && !string.IsNullOrWhiteSpace(drain.ReceiverVfxPath))
                GrowthVfxPlayer.KeepProximity((nint)actor, actor->EntityId, drain.ReceiverVfxPath, false, position,
                    sizeDrain: true);
            if (drain.SourceVfxEnabled && !string.IsNullOrWhiteSpace(drain.SourceVfxPath))
                foreach (var hit in nearbyTargets!)
                    GrowthVfxPlayer.KeepProximity(hit.Target.Address, hit.Target.EntityId, drain.SourceVfxPath, true,
                        new Vector3(hit.Target.Position.X, hit.Target.Position.Y, hit.Target.Position.Z),
                        attachToSource: true, sizeDrain: true);
        }
        // Source cadence is independent from release timing. Crystals use the
        // configured interval; size drain retains its own one-second clock.
        bool proximityActive = aetherCount + drainCount > 0;
        var proximityHits = charState.Aether.Advance(aetherCount, drainCount, deltaSeconds, settings.AetherHitIntervalSeconds);
        void QueueGrowth(EarnedGrowth earned, bool proximity, bool ignoreLimit = false,
            bool immediate = false, float emoteBypassFraction = 0)
        {
            float addedGrowth = (float)earned.Growth;
            float healthLostRatio = (float)earned.DamageRatio;
            if (addedGrowth <= 0f) return;
            bool released = GrowthContribution.Queue(ref charState.GrowthMultiplier, ref charState.PendingGrowth,
                ref charState.PendingDamageRatio, ref charState.AccumulatorRemainingSeconds,
                addedGrowth, healthLostRatio, GrowthReleaseTiming.ForQueue(charState.AccumulatorRemainingSeconds,
                    settings, accumulatorDelay, immediate, Random.Shared.NextDouble), immediate);
            charState.Bridge.Queue(addedGrowth, settings.GrowthBridgePercent,
                released ? 0 : charState.AccumulatorRemainingSeconds, settings.OvershootDuration, ignoreLimit, emoteBypassFraction,
                released, settings.GrowthOvershootPercent > 0 ? settings.GrowthOvershootRisePercent : 0);
            if (released)
            {
                if (ignoreLimit) charState.Aether.Bonus += addedGrowth;
                releasedGrowth = true;
            }
            else
            {
                charState.PendingLimits.Queue(addedGrowth, proximity, ignoreLimit);
                // Combat gating tracks proximity independently from limit policy.
                if (proximity)
                {
                    charState.Aether.PendingGrowth += addedGrowth;
                    charState.Aether.PendingDamageRatio = Math.Min(1f, charState.Aether.PendingDamageRatio + healthLostRatio);
                }
            }
        }
        var immediate = settings.GrowthFromDelta && !disable
            ? immediateGrowth.TakeContributions(actor->EntityId, (nint)actor) : default;
        float immediateAmount = immediate.Total;
        if (immediateAmount > 0)
        {
            QueueGrowth(new EarnedGrowth(immediateAmount, 0), false, immediate: true,
                emoteBypassFraction: immediate.Bypass / immediateAmount);
            charState.EmoteAllowance.Add(immediate.Bypass);
        }
        void Accumulate(float healthLostRatio, bool proximity, bool ignoreLimit)
        {
            healthLostRatio = Math.Min(healthLostRatio, settings.MaximumHealthLossRatioPerTrigger);
            float addedGrowth = GrowthScalingMath.CalculateGain(healthLostRatio, settings.DeltaGrowthMultiplier,
                growthMultiplierBeforeRelease, settings.ScaleGrowthWithSize);
            // Real damage/preview never fills the proximity reserve.
            var earned = proximity ? charState.Digestion.Absorb(addedGrowth, healthLostRatio, settings.Digestion)
                : new EarnedGrowth(addedGrowth, healthLostRatio);
            QueueGrowth(earned, proximity, ignoreLimit);
        }
        if (settings.GrowthFromDelta && !disable && !inactiveForCombat && !aetherWithoutHp)
        {
            float healthLost = preview != null ? preview.HitRatio * maxhp : charState.PreviousHealth - health;
            if (healthLost > 0f) Accumulate(healthLost / maxhp, false, settings.DamageIgnoreSizeLimit);
        }
        if (proximityHits.Crystals && nearbyCrystals != null)
            foreach (var hit in nearbyCrystals) Accumulate(hit.Ratio, true, settings.AetherIgnoreSizeLimit);
        if (proximityHits.Drain && nearbyTargets != null)
            foreach (var hit in nearbyTargets) Accumulate(hit.Ratio, true, drain.IgnoreSizeLimit);

        bool digestionPaused = !settings.GrowthFromDelta || disable || !aliveForDigestion ||
            Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51];
        var reserveGrowth = charState.Digestion.Advance(digestionPaused, deltaSeconds, settings.Digestion);
        bool digesting = settings.Digestion.Enabled && !digestionPaused &&
            (charState.Digestion.HasGrowth || reserveGrowth > 0);

        if (!settings.GrowthFromDelta || disable)
        {
            // Pending growth must never survive disabling the mode, entering
            // PvP, disabling the plugin, or removing the actor from its list.
            charState.PendingGrowth = 0f;
            charState.PendingLimits = default;
            charState.PendingDamageRatio = 0f;
            charState.AccumulatorRemainingSeconds = 0f;
            charState.Aether = default;
            charState.EmoteAllowance = default;
        }
        else if (charState.PendingGrowth > 0f)
        {
            float windowMaximum = GrowthReleaseTiming.ActiveWindowMaximum(settings);
            bool releasePendingGrowth =
                windowMaximum <= 0f || (inactiveForCombat && charState.Aether.PendingGrowth <= 0f);
            if (!releasePendingGrowth)
            {
                // Recovery changes future windows, not this deadline. Only an
                // explicit settings limit can shorten the active window.
                charState.AccumulatorRemainingSeconds = Math.Min(
                    charState.AccumulatorRemainingSeconds,
                    windowMaximum);
                charState.AccumulatorRemainingSeconds = Math.Max(
                    0f,
                    charState.AccumulatorRemainingSeconds - deltaSeconds);
                releasePendingGrowth =
                    charState.AccumulatorRemainingSeconds <= 0f;
            }

            if (releasePendingGrowth)
            {
                charState.GrowthMultiplier += charState.PendingGrowth;
                charState.Aether.Bonus += charState.PendingLimits.Take();
                charState.Aether.PendingGrowth = charState.Aether.PendingDamageRatio = 0f;
                charState.PendingGrowth = 0f;
                charState.PendingDamageRatio = 0f;
                charState.AccumulatorRemainingSeconds = 0f;
                releasedGrowth = true;
            }
        }
        else
        {
            charState.AccumulatorRemainingSeconds = 0f;
        }

        if (charState.PendingGrowth <= 0f) charState.Bridge.ReleaseQueued();

        charState.GrowthChains ??= new();
        if (digestionPaused || charState.ChainTerritory != ClientState.TerritoryType)
            charState.GrowthChains.Clear();
        charState.ChainTerritory = ClientState.TerritoryType;
        // Advance before adding this frame's root so the first link always waits.
        GrowthPulse? chainPulse = digestionPaused ? null :
            charState.GrowthChains.Advance(deltaSeconds, settings.GrowthBonuses, Random.Shared.NextDouble);
        var accumulationFx = settings.AccumulatingEffects;
        bool feedbackAllowed = settings.GrowthFromDelta && !disable && (actor->Health > 0 || aetherWithoutHp);
        charState.AfterglowActive = charState.Afterglow.Advance(feedbackAllowed,
            charState.PendingGrowth > 0f || proximityActive || releasedGrowth || chainPulse.HasValue || digesting, accumulationFx, deltaSeconds);
        if (feedbackAllowed && accumulationFx.Enabled && (charState.PendingGrowth > 0f || charState.AfterglowActive))
            for (int layer = 0; layer < Math.Min(16, accumulationFx.Paths.Count); layer++)
                GrowthVfxPlayer.KeepProximity((nint)actor, actor->EntityId, accumulationFx.Paths[layer], false,
                    position, accumulatorLayer: layer, durationSeconds: layer < accumulationFx.Durations.Count ? accumulationFx.Durations[layer] : 0f);

        // Measure the damage-driven release before capping earned growth so a
        // character already at the cap can still display a temporary pulse.
        float pulseGrowthAmount = Math.Max(
            0f, charState.GrowthMultiplier - growthMultiplierBeforeRelease);
        bool normalReleased = releasedGrowth && pulseGrowthAmount > 0;
        GrowthPulse? rootPulse = null;
        float rootBypass = Math.Max(0, charState.Aether.Bonus - aetherBonusBeforeRelease) +
            Math.Max(0, charState.EmoteAllowance.Bonus - emoteBonusBeforeRelease);
        // Preserve the requested amount for visual pulses, even when capped.
        // Apply actual size separately so blocked growth cannot spill into a
        // chain's, exceptional bonus's or later source's bypass allowance.
        if (normalReleased)
            charState.GrowthMultiplier = GrowthLimitPolicy.Apply(growthMultiplierBeforeRelease,
                pulseGrowthAmount, rootBypass, settings.LimitDeltaGrowth, settings.DeltaMaxScaleMultiplier);
        if (normalReleased && feedbackAllowed)
        {
            float aether = charState.Aether.Bonus - aetherBonusBeforeRelease;
            float emote = charState.EmoteAllowance.Bonus - emoteBonusBeforeRelease;
            var pulse = GrowthBonusRolls.Pulse(pulseGrowthAmount, aether, emote,
                false, settings.GrowthBonuses, Random.Shared.NextDouble);
            rootPulse = pulse;
            // Schedule from the unboosted root; exceptional multipliers never
            // compound into the amounts of subsequent links.
            if (!digestionPaused)
                charState.GrowthChains.Start(pulseGrowthAmount, aether, emote, settings.GrowthBonuses, Random.Shared.NextDouble);
            charState.GrowthMultiplier = GrowthLimitPolicy.Apply(growthMultiplierBeforeRelease,
                pulse.Growth, pulse.BypassGrowth, settings.LimitDeltaGrowth, settings.DeltaMaxScaleMultiplier);
            charState.EmoteAllowance.AddExceptional(pulse.ExceptionalAllowance);
            pulseGrowthAmount = pulse.Growth;
        }
        if (chainPulse is { } followup)
        {
            // Credit only when the link actually fires. It never enters the
            // accumulator, reserve deposits or bridge queue.
            float settledBefore = settings.LimitDeltaGrowth
                ? Math.Min(charState.GrowthMultiplier, charState.EmoteAllowance.Cap(settings.DeltaMaxScaleMultiplier, charState.Aether.Bonus))
                : charState.GrowthMultiplier;
            charState.GrowthMultiplier = GrowthLimitPolicy.Apply(settledBefore,
                followup.Growth, followup.BypassGrowth, settings.LimitDeltaGrowth, settings.DeltaMaxScaleMultiplier);
            charState.Aether.Bonus = (float)Math.Min(float.MaxValue, (double)charState.Aether.Bonus + followup.Aether);
            charState.EmoteAllowance.Bonus = (float)Math.Min(float.MaxValue, (double)charState.EmoteAllowance.Bonus + followup.Emote);
            charState.EmoteAllowance.AddExceptional(followup.ExceptionalAllowance);
            float settledAfter = settings.LimitDeltaGrowth
                ? Math.Min(charState.GrowthMultiplier, charState.EmoteAllowance.Cap(settings.DeltaMaxScaleMultiplier, charState.Aether.Bonus))
                : charState.GrowthMultiplier;
            charState.LastChainRequestedGrowth = followup.Growth;
            charState.LastChainCreditedGrowth = Math.Max(0, settledAfter - settledBefore);
            pulseGrowthAmount = (float)Math.Min(float.MaxValue, (double)pulseGrowthAmount + followup.Growth);
            releasedGrowth = true;
        }

        // Reserve-driven ambient growth goes straight into settled size every frame, even
        // during feeding. Keep it out of pulse magnitude, damage/BPM, the
        // accumulator and bridge so it cannot generate recursive bonus growth.
        // Only credited settled size counts: never overshoot or a normal pulse's
        // excess above its limit. Reserve output has its own limit rule,
        // independent of whatever sources deposited that reserve.
        float digestionSize = settings.LimitDeltaGrowth
            ? Math.Min(charState.GrowthMultiplier, charState.EmoteAllowance.Cap(settings.DeltaMaxScaleMultiplier, charState.Aether.Bonus))
            : charState.GrowthMultiplier;
        reserveGrowth = DigestionReserve.ProportionalGain(reserveGrowth, digestionSize,
            settings.LimitDeltaGrowth && !settings.Digestion.IgnoreSizeLimit, settings.DeltaMaxScaleMultiplier);
        charState.GrowthMultiplier = (float)Math.Min(float.MaxValue, (double)charState.GrowthMultiplier + reserveGrowth);
        if (settings.Digestion.IgnoreSizeLimit) charState.EmoteAllowance.Add((float)reserveGrowth);

        // Pay bridge growth only after measuring the actual release. It never
        // becomes another hit, pulse, reserve deposit or recursive bridge.
        if (!feedbackAllowed || settings.GrowthBridgePercent <= 0) charState.Bridge.Clear();
        var bridgeGain = charState.Bridge.Advance(deltaSeconds);
        charState.GrowthMultiplier = GrowthLimitPolicy.Apply(charState.GrowthMultiplier,
            bridgeGain.Growth, (float)Math.Min(float.MaxValue, (double)bridgeGain.AetherBonus + bridgeGain.EmoteBonus),
            settings.LimitDeltaGrowth, settings.DeltaMaxScaleMultiplier);
        charState.Aether.Bonus += bridgeGain.AetherBonus;
        charState.EmoteAllowance.Add(bridgeGain.EmoteBonus);
        bool bridging = charState.Bridge.HasGrowth || bridgeGain.Growth > 0;


        if (settings.GrowthFromDelta && settings.LimitDeltaGrowth)
        {
            charState.GrowthMultiplier = Math.Min(
                charState.GrowthMultiplier,
                charState.EmoteAllowance.Cap(settings.DeltaMaxScaleMultiplier, charState.Aether.Bonus));
        }

        bool triggerOvershoot = settings.GrowthFromDelta && !disable &&
            releasedGrowth && pulseGrowthAmount > 0f && settings.GrowthOvershootPercent > 0f;

        // Account for every due pulse before optional feedback. A coincident
        // normal release and chain link are both credited exactly once.
        for (int eventIndex = 0; eventIndex < 2; eventIndex++)
        {
            var pulseEvent = eventIndex == 0 ? rootPulse : chainPulse;
            if (pulseEvent is not { } pulse) continue;
            if (!pulse.IsChain && aliveForDigestion)
                charState.AccumulatorPacing.OnGrowthPulse(settings.AccumulatorDelaySeconds,
                    settings.AccumulatorDelayIncreaseSeconds, settings.AccumulatorMaximumDelaySeconds);
            if (!digestionPaused)
            {
                // Every exceptional root or chain link deposits once. Initialize
                // an empty reserve before applying this pulse's rate reduction.
                if (pulse.Exceptional)
                    charState.Digestion.AddFullReserves(settings.GrowthBonuses.ExceptionalReserveFills, settings.Digestion);
                charState.Digestion.OnGrowthPulse(settings.Digestion);
            }
            long currentTick = Environment.TickCount64;
            if (charState.GrowthReleaseCount > 0)
                charState.LastGrowthReleaseIntervalSeconds = (currentTick - charState.LastGrowthReleaseTick) / 1000f;
            charState.LastGrowthReleaseTick = currentTick;
            charState.GrowthReleaseCount++;
            if (pulse.IsChain) charState.ChainPulseCount++;
            if (pulse.Exceptional) charState.ExceptionalPulseCount++;
        }

        if (!digestionPaused && !normalReleased)
            charState.AccumulatorPacing.AdvanceRecovery(deltaSeconds, settings.AccumulatorDelaySeconds,
                settings.AccumulatorDelayIncreaseSeconds, settings.AccumulatorMaximumDelaySeconds,
                settings.AccumulatorRecoveryDelaySeconds, settings.AccumulatorRecoveryPerSecond);

        if (!settings.GrowthFromDelta || disable || settings.GrowthOvershootPercent <= 0f)
            charState.GrowthVisual.CancelPulse();

        // Ambient decay is exclusive to Growth From Delta.
        if (settings.GrowthFromDelta &&
            !charState.AfterglowActive &&
            !proximityActive && !digesting && !bridging && charState.GrowthChains.PendingCount == 0 &&
            charState.PendingGrowth <= 0f &&
            !charState.GrowthVisual.IsPulsing &&
            !triggerOvershoot && !releasedGrowth && immediateAmount <= 0f &&
            charState.GrowthMultiplier > 1.0f)
        {
            float decayMultiplier =
                outOfCombat && !disable
                    ? settings.OutOfCombatDecayMultiplier
                    : 1.0f;
            float shrinkAmount =
                settings.AmbientShrinkRate *
                decayMultiplier *
                deltaSeconds;
            charState.GrowthMultiplier = Math.Max(
                1.0f,
                charState.GrowthMultiplier - shrinkAmount);
            charState.Aether.Decay(charState.EmoteAllowance.Decay(shrinkAmount));
            if (charState.GrowthMultiplier <= 1f) charState.AccumulatorPacing.Reset();
        }

        float intendedTargetScale = disable
            ? charState.PlayerScale
            : settings.GrowthFromDelta
                ? charState.PlayerScale * charState.GrowthMultiplier
                : inactiveForCombat
                    ? charState.PlayerScale
                    : settings.GrowFromDamage
                        ? Math.Clamp(
                            settings.MaxScaleMultiplier -
                            (settings.MaxScaleMultiplier * hpRatio),
                            settings.MinScaleMultiplier,
                            settings.MaxScaleMultiplier) * charState.PlayerScale
                        : Math.Clamp(
                            hpRatio,
                            settings.MinScaleMultiplier,
                            float.PositiveInfinity) * charState.PlayerScale;

        float maximumAllowedScale = float.PositiveInfinity;
        if (settings.GrowthFromDelta && settings.LimitDeltaGrowth)
        {
            maximumAllowedScale =
                charState.PlayerScale * charState.EmoteAllowance.Cap(settings.DeltaMaxScaleMultiplier, charState.Aether.Bonus);
            intendedTargetScale = Math.Min(
                intendedTargetScale,
                maximumAllowedScale);
        }

        if (triggerOvershoot)
        {
            float pulseReference = settings.ScaleGrowthWithSize
                ? Math.Max(1f, growthMultiplierBeforeRelease) : 1f;
            for (int eventIndex = 0; eventIndex < 2; eventIndex++)
            {
                var pulse = eventIndex == 0 ? rootPulse : chainPulse;
                if (!pulse.HasValue) continue;
                charState.GrowthVisual.StartPulse(
                    charState.PlayerScale * pulseReference * GrowthOvershootPulse.BoostSmallRelease(
                        pulse.Value.Growth / pulseReference, settings.GrowthOvershootSmallBoost,
                        settings.GrowthOvershootBoostRangePercent) * settings.GrowthOvershootPercent / 100f,
                    settings.OvershootDuration, settings.GrowthOvershootRisePercent, chain: pulse.Value.IsChain);
            }
        }

        scale = charState.GrowthVisual.Update(previousScale, intendedTargetScale,
            settings.Speed / 100f, maximumAllowedScale,
            settings.GrowthFromDelta ? charState.PlayerScale : float.NegativeInfinity,
            deltaSeconds);
        float appliedMultiplier = scale / charState.PlayerScale;
        draw->Scale = new Vector3(
            charState.Transform.X.Apply(draw->Scale.X, charState.Transform.X.Baseline * appliedMultiplier),
            charState.Transform.Y.Apply(draw->Scale.Y, charState.Transform.Y.Baseline * appliedMultiplier),
            charState.Transform.Z.Apply(draw->Scale.Z, charState.Transform.Z.Baseline * appliedMultiplier));
        actor->Scale = charState.Transform.ActorScale.Apply(actor->Scale,
            charState.Transform.ActorScale.Baseline * appliedMultiplier);
        charState.ObservedScale = draw->Scale.Y;

        float visibleScaleMultiplier =
            charState.PlayerScale > 0f
                ? scale / charState.PlayerScale
                : 1f;

        bool playerProfileHeight = actorGroup == SCActorGroup.Player &&
            ObjectTable.SearchByEntityId(actor->EntityId) is IPlayerCharacter heightPlayer &&
            Configuration.PlayerProfileHeight.Includes(GetPlayerIdentity(heightPlayer));
        float desiredHeightOffset = actorGroup == SCActorGroup.Self ? Configuration.SelfFlatHeightOffset :
            playerProfileHeight ? Configuration.PlayerProfileHeight.Offset : 0f;
        // Select a replacement flat offset before the unchanged growth-height addition.
        bool poseAllowed = !disable && !charState.Transform.ScaleConflict && actor->Health > 0;
        bool sitting = false;
        if (poseAllowed && settings.EnableSitHeightOffset && actor->EmoteController.OwnerObject != null &&
            FFXIVClientStructs.FFXIV.Client.Game.Control.EmoteController.MemberFunctionPointers.GetPosture != null)
        {
            var posture = actor->EmoteController.GetPosture();
            sitting = posture is FFXIVClientStructs.FFXIV.Client.Game.Control.EmoteController.Posture.SittingOnGround
                or FFXIVClientStructs.FFXIV.Client.Game.Control.EmoteController.Posture.SittingInChair;
        }
        desiredHeightOffset = PoseHeightOffset.Select(desiredHeightOffset, poseAllowed, sitting,
            settings.EnableSitHeightOffset, settings.SitHeightOffset,
            settings.EmoteGrowth.HeightFor(actor->EmoteController.EmoteId));

        if (settings.GrowthFromDelta && !charState.Transform.ScaleConflict &&
            settings.EnableDeltaHeightOffset &&
            charState.PlayerScale > 0f)
        {
            // Follow the visible scale so height also follows overshoot, normal
            // ambient decay, and the faster out-of-combat return.
            desiredHeightOffset = PoseHeightOffset.WithGrowth(desiredHeightOffset,
                visibleScaleMultiplier, settings.DeltaHeightOffsetPerScale);
        }

        if (actorGroup == SCActorGroup.Self || playerProfileHeight)
        {
            charState.SelfRootHeightOffset = desiredHeightOffset;
            // Switching to profile translation must remove our previous DrawOffset
            // addition, otherwise the same growth height is applied twice.
            if (playerProfileHeight && (charState.HasDrawOffset || charState.Transform.Height.Owned))
            {
                var oldOffset = actor->GameObject.DrawOffset;
                float restored = charState.Transform.Height.Restore(oldOffset.Y);
                if (restored != oldOffset.Y) actor->GameObject.SetDrawOffset(oldOffset.X, restored, oldOffset.Z);
                charState.HasDrawOffset = false;
                charState.LastAppliedDrawOffsetY = restored;
                sessionHeights.SaveOwnership(HeightKey(actor), charState.Transform.Height);
            }
        }
        else if (charState.HasDrawOffset || charState.Transform.Height.Owned || desiredHeightOffset != 0f)
        {
            ApplyHeightOffset(actor, ref charState, desiredHeightOffset);
        }

        charState.PreviousHealth = health;
        charState.PreviousScale = scale;
        // Commit consumed HP/proximity inputs, accumulator deadlines, chain
        // accounting and transforms BEFORE calling optional playback APIs.
        // A playback exception must never make next frame replay this input.
        CharacterIdToLastScaleMap[actor->EntityId] = charState;
        if (rootPulse.HasValue || chainPulse.HasValue)
        {
            try { PlayReleasedGrowthFeedback(actor, actorGroup, settings, rootPulse, chainPulse, ref charState); }
            finally
            {
                // Preserve successful cooldown updates even if later feedback
                // fails. Logical growth was already committed above.
                CharacterIdToLastScaleMap[actor->EntityId] = charState;
            }
        }
    }

    private unsafe void PlayReleasedGrowthFeedback(Character* actor, SCActorGroup actorGroup,
        GrowthSettings settings, GrowthPulse? rootPulse, GrowthPulse? chainPulse, ref SCCharacterState charState)
    {
        for (int eventIndex = 0; eventIndex < 2; eventIndex++)
        {
            var pulseEvent = eventIndex == 0 ? rootPulse : chainPulse;
            if (pulseEvent is not { } pulse) continue;
            long currentTick = Environment.TickCount64;
            if (pulse.IsChain)
            {
                TryPlayBonusVfx(actor, settings.GrowthBonuses.ChainVfxEnabled,
                    settings.GrowthBonuses.ChainVfxLayers, chain: true);
                TryPlayPulseSound(actor, actorGroup, PulseSoundKind.Chain, settings.GrowthBonuses.ChainSound, charState.GrowthMultiplier, firstChainLink: pulse.FirstChainLink);
            }
            if (pulse.Exceptional)
            {
                TryPlayBonusVfx(actor, settings.GrowthBonuses.ExceptionalVfxEnabled, settings.GrowthBonuses.VfxLayers);
                TryPlayPulseSound(actor, actorGroup, PulseSoundKind.Exceptional, settings.GrowthBonuses.ExceptionalSound, charState.GrowthMultiplier);
            }
            // Chain links have their own VFX/SCD only. In particular, never
            // fall through into normal effects or the emote/TMB handlers.
            // Scale overshoot was applied independently before this feedback.
            if (pulse.IsChain) continue;
            long soundCooldownMilliseconds =
                (long)(settings.DeltaGrowthSoundCooldownSeconds * 1000f);
            bool soundCooldownElapsed =
                soundCooldownMilliseconds <= 0 ||
                charState.LastDeltaGrowthSoundTick == 0 ||
                currentTick - charState.LastDeltaGrowthSoundTick >= soundCooldownMilliseconds;

            if (soundCooldownElapsed &&
                TryPlayDeltaGrowthSound(actor, settings, false, charState.GrowthMultiplier) == null)
            {
                charState.LastDeltaGrowthSoundTick = currentTick;
            }

            long vfxCooldownMilliseconds =
                (long)(settings.DeltaGrowthVfxCooldownSeconds * 1000f);
            bool vfxCooldownElapsed =
                vfxCooldownMilliseconds <= 0 ||
                charState.LastDeltaGrowthVfxTick == 0 ||
                currentTick - charState.LastDeltaGrowthVfxTick >= vfxCooldownMilliseconds;

            if (vfxCooldownElapsed &&
                TryPlayDeltaGrowthVfx(
                    actor,
                    settings,
                    false) == null)
            {
                charState.LastDeltaGrowthVfxTick = currentTick;
            }

            if (actorGroup == SCActorGroup.Monster)
                monsterAnimations.Pulse(actor, Configuration.MonsterAnimationsFor(ObjectTable.SearchByEntityId(actor->EntityId)?.Name.TextValue ?? string.Empty), TryResolveActionTimeline);
            if (actorGroup is SCActorGroup.Self or SCActorGroup.Player)
            {
                long animationCooldownMilliseconds =
                    (long)(settings.DeltaGrowthAnimationCooldownSeconds * 1000f);
                bool animationCooldownElapsed =
                    animationCooldownMilliseconds <= 0 ||
                    charState.LastDeltaGrowthAnimationTick == 0 ||
                    currentTick - charState.LastDeltaGrowthAnimationTick >=
                    animationCooldownMilliseconds;

                if (animationCooldownElapsed && settings.EnableDeltaGrowthAnimation &&
                    TryPlayDeltaGrowthAnimation(actor, settings, false) == null)
                {
                    charState.LastDeltaGrowthAnimationTick = currentTick;
                }
            }
        }

    }

    internal unsafe string TestDeltaGrowthSound(GrowthSettings settings)
    {
        var localPlayer = ObjectTable.LocalPlayer;
        if (localPlayer == null)
        {
            return "Cannot test: the local player is unavailable.";
        }

        string? error = TryPlayDeltaGrowthSound(
            (Character*)localPlayer.Address,
            settings,
            true,
            TryGetCharacterState((Character*)localPlayer.Address, out var soundState)
                ? soundState.GrowthMultiplier : 1f);
        if (error != null)
        {
            return error;
        }

        int soundCount = GetScdSoundCount(settings.DeltaGrowthSoundPath);
        return $"Playback request accepted. SCD entries: {soundCount}; " +
               $"requested index: {settings.DeltaGrowthSoundIndex}.";
    }

    private unsafe string? TryPlayDeltaGrowthSound(
        Character* actor,
        GrowthSettings settings,
        bool ignoreEnabled,
        float settledScale = 1f)
    {
        if ((!ignoreEnabled && !settings.EnableDeltaGrowthSound) ||
            settings.DeltaGrowthSoundVolume <= 0f)
        {
            return "Sound is disabled or its volume is zero.";
        }

        return TryPlayGrowthScd(actor, settings.DeltaGrowthSoundPath, settings.DeltaGrowthSoundIndex,
            SoundVolumeScaling.ForSize(settings.DeltaGrowthSoundSizeDrivenVolume,
                settings.DeltaGrowthSoundVolume, settledScale,
                settings.DeltaGrowthSoundVolumeGainPerScale, settings.DeltaGrowthSoundMaximumVolume),
            SoundPlaybackRate.ForSize(settings.DeltaGrowthSoundSizeDrivenRate, settledScale,
                settings.DeltaGrowthSoundRateDropPerScale, settings.DeltaGrowthSoundMinimumRate));
    }

    private unsafe string TryPlayPulseSound(Character* actor, SCActorGroup group, PulseSoundKind kind,
        PulseSoundSettings settings, float scale, bool test = false, bool firstChainLink = true)
    {
        if (actor == null) return "Actor unavailable.";
        var position = actor->GameObject.Position;
        if (kind == PulseSoundKind.Chain)
            return pulseSounds.ChainPulse((int)group, (nint)actor, actor->EntityId, settings,
                scale, position.X, position.Y, position.Z, firstChainLink, test);
        return pulseSounds.Play((int)group, kind, (nint)actor, actor->EntityId, settings,
            scale, position.X, position.Y, position.Z, test);
    }

    internal string PulseSoundStatus(SCActorGroup group, PulseSoundKind kind) => pulseSounds.Status((int)group, kind);
    internal void StopPulseSound(SCActorGroup group, PulseSoundKind kind) => pulseSounds.Stop((int)group, kind);
    internal unsafe void TestPulseSound(SCActorGroup group, PulseSoundKind kind, PulseSoundSettings settings)
    {
        var player = ObjectTable.LocalPlayer;
        if (player == null) return;
        settings.Validate();
        var actor = (Character*)player.Address;
        TryPlayPulseSound(actor, group, kind, settings,
            TryGetCharacterState(actor, out var state) ? state.GrowthMultiplier : 1f, test: true);
    }

    private PulseSoundSettings? CurrentPulseSoundSettings(int group, PulseSoundKind kind)
    {
        var profile = GetSettings((SCActorGroup)group);
        bool enabled = (SCActorGroup)group switch
        {
            SCActorGroup.Self => Configuration.AffectSelf,
            SCActorGroup.Player => Configuration.AffectPlayers,
            SCActorGroup.Monster => true,
            _ => false,
        };
        if (!enabled || !profile.GrowthFromDelta) return null;
        var bonus = profile.GrowthBonuses;
        if (kind == PulseSoundKind.Chain && !bonus.ChainsEnabled || kind == PulseSoundKind.Exceptional && !bonus.ExceptionalEnabled) return null;
        return kind == PulseSoundKind.Chain ? bonus.ChainSound : bonus.ExceptionalSound;
    }

    private void UpdatePulseSounds(bool completed)
    {
        bool available = completed && Configuration.Enable && ClientState.IsLoggedIn && !ClientState.IsPvP &&
            !Condition[ConditionFlag.BetweenAreas] && !Condition[ConditionFlag.BetweenAreas51];
        if (pulseSoundTerritory != ClientState.TerritoryType) pulseSounds.Dispose();
        pulseSoundTerritory = ClientState.TerritoryType;
        pulseSounds.Tick((float)Framework.UpdateDelta.TotalSeconds, available, CurrentPulseSoundSettings,
            (address, entity) => ObjectTable.SearchByEntityId(entity) is IBattleChara actor && actor.Address == address && actor.CurrentHp > 0,
            (address, entity) => CharacterIdToLastScaleMap.TryGetValue(entity, out var state) && state.ActorAddress == address,
            (address, entity) =>
            {
                var actor = ObjectTable.SearchByEntityId(entity);
                if (actor == null || actor.Address != address) return null;
                var p = actor.Position;
                bool tracked = CharacterIdToLastScaleMap.TryGetValue(entity, out var state) && state.ActorAddress == address;
                return new ChainSoundState(tracked && ((state.GrowthChains?.PendingCount ?? 0) > 0 || state.GrowthVisual.IsChainPulsing),
                    tracked ? state.GrowthMultiplier : 1, p.X, p.Y, p.Z);
            });
    }

    private unsafe string? TryPlayGrowthScd(Character* actor, string path, int index, float volume, float rate)
    {
        if (actor == null || index < 0 || !float.IsFinite(volume) || volume <= 0) return "Invalid sound settings.";
        path = (path ?? string.Empty).Trim().Replace('\\', '/');
        if (!path.StartsWith("sound/", StringComparison.OrdinalIgnoreCase) ||
            !path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
        {
            return "Invalid path: use a game path beginning with sound/ and ending in .scd.";
        }

        if (!DataManager.FileExists(path))
        {
            return $"SCD was not found in the game data: {path}";
        }

        int soundCount = GetScdSoundCount(path);
        if (soundCount <= 0)
        {
            return "The SCD was found, but it contains no playable sound entries.";
        }

        if (index >= soundCount)
        {
            return $"Sound index {index} is outside this " +
                   $"SCD's range of 0 to {soundCount - 1}.";
        }

        var position = actor->GameObject.Position;
        if (!float.IsFinite(position.X) ||
            !float.IsFinite(position.Y) ||
            !float.IsFinite(position.Z))
        {
            return "The actor has an invalid world position.";
        }

        return GrowthSoundPlayer.TryPlay(path, index, volume, position, rate);
    }

    private static int GetScdSoundCount(string path)
    {
        // Standard SCD files have a 0x30-byte header followed by a little-endian
        // Int16 sound-entry count. Reading only that count avoids shipping a full
        // SCD parser merely to validate a configured index.
        byte[]? data = DataManager.GetFile(path)?.Data;
        if (data == null || data.Length < 0x32)
        {
            return 0;
        }

        return BitConverter.ToUInt16(data, 0x30);
    }

    internal string CrystalVfxStatus(GrowthSettings settings) =>
        GrowthVfxPlayer.SourceStatus(settings.AetherSourceVfxPath, settings.AetherSourceVfxAttached);

    internal unsafe string TestDeltaGrowthVfx(GrowthSettings settings)
    {
        var localPlayer = ObjectTable.LocalPlayer;
        if (localPlayer == null)
        {
            return "Cannot test: the local player is unavailable.";
        }

        var actor = (Character*)localPlayer.Address;
        string? error = TryPlayDeltaGrowthVfx(
            actor,
            settings,
            true);
        return error ?? "Actor-root VFX created. It will be removed after the configured duration.";
    }

    private unsafe string? TryPlayDeltaGrowthVfx(
        Character* actor,
        GrowthSettings settings,
        bool ignoreEnabled)
    {
        if (!ignoreEnabled && !settings.EnableDeltaGrowthVfx)
        {
            return "Growth VFX is disabled.";
        }

        settings.ValidateGrowthLayers();
        var paths = new List<(string Path, float Duration, bool Restart, int Layer)>();
        if (!string.IsNullOrWhiteSpace(settings.DeltaGrowthVfxPath))
            paths.Add((settings.DeltaGrowthVfxPath, settings.DeltaGrowthVfxDurationSeconds, settings.DeltaGrowthVfxRestart, 0));
        for (int i = 0; i < settings.AdditionalGrowthVfxPaths.Count && i < 15; i++)
            if (!string.IsNullOrWhiteSpace(settings.AdditionalGrowthVfxPaths[i]))
                paths.Add((settings.AdditionalGrowthVfxPaths[i], settings.AdditionalGrowthVfxDurations[i], settings.AdditionalGrowthVfxRestart[i], i + 1));
        if (paths.Count == 0) return "Enter an AVFX path.";
        foreach (var layer in paths)
        {
            string path = layer.Path.Trim().Replace('\\', '/');
            if (path.StartsWith('/') || path.Contains("..", StringComparison.Ordinal) ||
                !path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
                return $"Layer {layer.Layer + 1}: invalid AVFX path.";
            if (!DataManager.FileExists(path)) return $"Layer {layer.Layer + 1}: AVFX not found: {path}";
        }
        string? firstError = null;
        foreach (var layer in paths)
        {
            string? error = GrowthVfxPlayer.TryPlay((nint)actor, layer.Path,
                layer.Duration, layer.Layer, actor->EntityId, layer.Restart);
            firstError ??= error;
        }
        return firstError;
    }

    private unsafe void TryPlayBonusVfx(Character* actor, bool enabled, List<BonusVfxLayer> layers, bool chain = false)
    {
        if (actor == null || !enabled) return;
        for (int i = 0; i < Math.Min(16, layers.Count); i++)
        {
            var layer = layers[i];
            if (layer == null || string.IsNullOrWhiteSpace(layer.Path)) continue;
            // The existing player validates the actor, model, AVFX path and
            // duration before creation. Separate channels preserve ordinary VFX.
            GrowthVfxPlayer.TryPlay((nint)actor, layer.Path, layer.DurationSeconds,
                i, actor->EntityId, layer.Restart, exceptional: !chain, chain: chain);
        }
    }

    internal unsafe string TestDeltaGrowthAnimation(GrowthSettings settings, string? selectedPath = null)
    {
        var localPlayer = ObjectTable.LocalPlayer;
        if (localPlayer == null)
        {
            return "Cannot test: the local player is unavailable.";
        }

        growthAnimationSafety.Retry();
        string? error = TryPlayDeltaGrowthAnimation(
            (Character*)localPlayer.Address,
            settings,
            true, selectedPath);
        if (error != null)
        {
            return error;
        }

        return "Animation timeline started locally.";
    }

    private unsafe string? TryPlayDeltaGrowthAnimation(
        Character* actor, GrowthSettings settings, bool ignoreEnabled, string? selectedPath = null)
        => growthAnimationSafety.Run(
            () => TryPlayDeltaGrowthAnimationCore(actor, settings, ignoreEnabled, selectedPath),
            ex => Log.Error(ex, "Growth animation paused; growth accounting continues. Use Retry animation in settings after resolving the playback error."));

    // Keep JIT resolution of this patch-sensitive API inside the guarded call.
    // A catch inside this method alone cannot catch its own MissingMethodException
    // when the runtime cannot compile the method body.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private unsafe string? TryPlayDeltaGrowthAnimationCore(
        Character* actor,
        GrowthSettings settings,
        bool ignoreEnabled,
        string? selectedPath)
    {
        if (!ignoreEnabled && !settings.EnableDeltaGrowthAnimation)
        {
            return "Growth animation is disabled.";
        }

        var localPlayer = ObjectTable.LocalPlayer;
        if (actor == null || localPlayer == null) return "Player unavailable.";
        if (localPlayer.Address != (nint)actor &&
            (ObjectTable.SearchByEntityId(actor->EntityId) is not IPlayerCharacter player ||
             player.Address != (nint)actor || !Configuration.AffectPlayers ||
             !Configuration.TrackedPlayerNames.Exists(n => string.Equals(n, GetPlayerIdentity(player), StringComparison.OrdinalIgnoreCase))))
            return "Growth animations require a selected player.";

        if (actor->Mode != CharacterModes.Normal)
        {
            return "The player is not in a normal animation state. " +
                   "The growth animation was not allowed to interrupt it.";
        }

        string? chosen = selectedPath ?? GrowthAnimationChoice.Select(settings.GetGrowthAnimationChoices(), Random.Shared.NextDouble());
        if (chosen == null) return "None selected.";
        if (!TryResolveActionTimeline(
                chosen,
                out ushort actionTimelineId,
                out string error))
        {
            return error;
        }

        // Current FFXIVClientStructs returns bool (the former void ABI was removed).
        // Discarding the value preserves playback semantics and requires the
        // current non-void signature at build time.
        _ = actor->Timeline.PlayActionTimeline(actionTimelineId);
        return null;
    }

    internal static bool TryResolveActionTimeline(
        string configuredPath,
        out ushort actionTimelineId,
        out string error)
    {
        actionTimelineId = 0;
        error = string.Empty;

        string path = configuredPath?.Trim().Replace('\\', '/') ?? string.Empty;
        if (path.Length == 0 ||
            path.StartsWith('/') ||
            path.Contains("..", StringComparison.Ordinal) ||
            !path.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase))
        {
            error = "Invalid path: paste a game ActionTimeline path ending in .tmb.";
            return false;
        }

        string pathWithoutExtension = path[..^4].TrimEnd('/');
        uint bestRowId = 0;
        int bestKeyLength = -1;

        foreach (var timeline in DataManager.GetExcelSheet<ActionTimeline>())
        {
            string key = timeline.Key.ExtractText().Trim().Replace('\\', '/');
            if (key.Length == 0)
            {
                continue;
            }

            bool matches =
                pathWithoutExtension.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                pathWithoutExtension.EndsWith(
                    "/" + key,
                    StringComparison.OrdinalIgnoreCase);
            if (matches && key.Length > bestKeyLength)
            {
                bestRowId = timeline.RowId;
                bestKeyLength = key.Length;
            }
        }

        if (bestRowId == 0)
        {
            error = "No ActionTimeline row matches that TMB path. Use a path copied " +
                    "from VFXEditor's TMB selector, not an arbitrary local file path.";
            return false;
        }

        if (bestRowId > ushort.MaxValue)
        {
            error = $"ActionTimeline row {bestRowId} is outside the playable range.";
            return false;
        }

        actionTimelineId = (ushort)bestRowId;
        return true;
    }

    private unsafe void ApplyHeightOffset(
        Character* actor,
        ref SCCharacterState charState,
        float desiredHeightOffset)
    {
        var currentOffset = actor->GameObject.DrawOffset;
        float target = charState.Transform.Height.Baseline + desiredHeightOffset;
        float result = charState.Transform.Height.Apply(currentOffset.Y, target);
        if (result != currentOffset.Y)
            actor->GameObject.SetDrawOffset(currentOffset.X, result, currentOffset.Z);
        charState.BaseDrawOffsetY = charState.Transform.Height.Baseline;
        charState.LastAppliedDrawOffsetY = result;
        charState.HasDrawOffset = charState.Transform.Height.Owned;
        sessionHeights.SaveOwnership(HeightKey(actor), charState.Transform.Height);

    }

    private unsafe void RefreshDrainSources(bool allowed)
    {
        drainSources.BeginFrame();
        if (!allowed) return;
        foreach (var obj in ObjectTable)
        {
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
            if (native == null) continue;
            var kind = native->ObjectKind;
            bool player = kind == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc;
            bool npc = kind is FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.BattleNpc
                or FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.EventNpc
                or FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Companion
                or FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Retainer;
            if ((!player && !npc) || native->IsDead() || native->DrawObject == null) continue;
            var p = native->Position;
            drainSources.Add(new SizeDrainSources.Source(obj.Address, obj.EntityId,
                new System.Numerics.Vector3(p.X, p.Y, p.Z), obj.Name.TextValue, player));
        }
    }

    private void RefreshTrackedActorCaches()
    {
        TrackedPlayerEntityIds.Clear();
        TrackedMonsterEntityIds.Clear();
        TrackedActorRefreshElapsed = 0f;
        TrackedActorRefreshRequested = false;

        var desiredPlayerIdentities = new HashSet<string>(
            Configuration.TrackedPlayerNames,
            StringComparer.OrdinalIgnoreCase);
        uint localPlayerEntityId = ObjectTable.LocalPlayer?.EntityId ?? 0;

        // This is the only full object-table scan. It runs on demand and at most
        // once per second rather than once per framework update.
        foreach (var gameObject in ObjectTable)
        {
            if (gameObject is IPlayerCharacter playerCharacter)
            {
                if (playerCharacter.EntityId == localPlayerEntityId)
                {
                    continue;
                }

                string identity = GetPlayerIdentity(playerCharacter);
                if (desiredPlayerIdentities.Contains(identity))
                {
                    TrackedPlayerEntityIds[identity] = playerCharacter.EntityId;
                }

                continue;
            }

            if (gameObject is IBattleNpc &&
                Configuration.IsMonsterTracked(gameObject.Name.TextValue))
            {
                // Multiple monsters may share a name, so retain every matching ID.
                TrackedMonsterEntityIds.Add(gameObject.EntityId);
            }
        }
    }

    private static string GetPlayerIdentity(IPlayerCharacter playerCharacter)
        => $"{playerCharacter.Name.TextValue}@" +
           playerCharacter.HomeWorld.Value.Name.ExtractText();

    internal void InvalidateTrackedActorCaches()
        => TrackedActorRefreshRequested = true;

    private GrowthSettings GetSettings(SCActorGroup actorGroup)
        => actorGroup switch
        {
            SCActorGroup.Self => Configuration.SelfSettings,
            SCActorGroup.Player => Configuration.PlayerSettings,
            SCActorGroup.Monster => Configuration.MonsterSettings,
            _ => Configuration.SelfSettings,
        };

    private unsafe bool TryGetCharacterState(
        Character* actor,
        out SCCharacterState charState)
    {
        return CharacterIdToLastScaleMap.TryGetValue(actor->EntityId, out charState) &&
               charState.ActorAddress == (nint)actor;
    }

    private unsafe void RemoveStateAfterReturn(Character* actor)
    {
        if (!TryGetCharacterState(actor, out var state)) return;
        RestoreOwnedTransforms(actor, ref state);
        CharacterIdToLastScaleMap.Remove(actor->EntityId);
    }

    private unsafe void RestoreOwnedTransforms(Character* actor, ref SCCharacterState state)
    {
        if (!state.Transform.Ready) return;
        var draw = (CharacterBase*)actor->DrawObject;
        if (draw != null && state.Transform.DrawAddress == (nint)draw)
            draw->Scale = new Vector3(state.Transform.X.Restore(draw->Scale.X),
                state.Transform.Y.Restore(draw->Scale.Y), state.Transform.Z.Restore(draw->Scale.Z));
        actor->Scale = state.Transform.ActorScale.Restore(actor->Scale);
        var offset = actor->GameObject.DrawOffset;
        float y = state.Transform.Height.Restore(offset.Y);
        if (y != offset.Y) actor->GameObject.SetDrawOffset(offset.X, y, offset.Z);
        sessionHeights.SaveOwnership(HeightKey(actor), state.Transform.Height);
    }

    private unsafe string HeightKey(Character* actor)
    {
        if (ObjectTable.LocalPlayer?.Address == (nint)actor) return "self";
        var obj = ObjectTable.SearchByEntityId(actor->EntityId);
        return obj is IPlayerCharacter player ? "player:" + GetPlayerIdentity(player)
            : $"actor:{actor->EntityId:X}:{(nint)actor:X}";
    }

    internal unsafe void RecheckBaselines(SCActorGroup group)
    {
        foreach (var entry in new List<KeyValuePair<uint, SCCharacterState>>(CharacterIdToLastScaleMap))
        {
            if (entry.Value.ActorGroup != group) continue;
            var obj = ObjectTable.SearchByEntityId(entry.Key);
            var state = entry.Value;
            if (obj is not IBattleChara || obj.Address != state.ActorAddress) continue;
            var actor = (Character*)obj.Address;
            var draw = (CharacterBase*)actor->DrawObject;
            if (draw == null || !TryBindTransforms(actor, draw, out var rebound)) continue;
            rebound.Height = sessionHeights.RecheckOwnership(HeightKey(actor), actor->GameObject.DrawOffset.Y);
            state.Transform = rebound;
            state.PlayerScale = rebound.Y.Baseline;
            state.PreviousScale = state.ObservedScale = draw->Scale.Y;
            // Resume smoothly from the current visible value. Keep earned and
            // pending growth, but cancel the interrupted visual-only pulse.
            state.GrowthVisual = default;
            CharacterIdToLastScaleMap[entry.Key] = state;
        }
    }

    internal string TransformDiagnostics(SCActorGroup group)
    {
        var lines = new List<string>();
        foreach (var entry in CharacterIdToLastScaleMap)
        {
            var state = entry.Value;
            if (state.ActorGroup != group || !state.Transform.Ready) continue;
            string name = ObjectTable.SearchByEntityId(entry.Key)?.Name.TextValue ?? $"Actor {entry.Key:X}";
            var settings = GetSettings(state.ActorGroup);
            float nextDelay = state.AccumulatorPacing.Delay(settings.AccumulatorDelaySeconds,
                settings.AccumulatorDelayIncreaseSeconds, settings.AccumulatorMaximumDelaySeconds);
            lines.Add($"{name}: Base {state.PlayerScale:0.000} | Current {state.ObservedScale:0.000} | " +
                $"Crystals {state.NearbyAetherSources} | Drain sources {state.NearbyDrainSources} | Growth {state.GrowthMultiplier:0.000} | Pending {state.PendingGrowth:0.000} | Reserve {state.Digestion.Growth:0.000} | Next delay {nextDelay:0.000}s | Window remaining {state.AccumulatorRemainingSeconds:0.000}s | Releases {state.GrowthReleaseCount} | Last release interval {(state.GrowthReleaseCount > 1 ? state.LastGrowthReleaseIntervalSeconds.ToString("0.000") + "s" : "n/a")}" +
                $" | Last chain gain {state.LastChainCreditedGrowth:0.######} / requested {state.LastChainRequestedGrowth:0.######}" +
                $" | Visual offsets: normal {state.GrowthVisual.NormalPulseOffset:0.######}, chain {state.GrowthVisual.ChainPulseOffset:0.######}" +
                $" | Chain pulses {state.ChainPulseCount} | Exceptional pulses {state.ExceptionalPulseCount} | Pending chains {state.GrowthChains?.PendingCount ?? 0} | Chain overflow {state.GrowthChains?.DroppedChains ?? 0}" +
                (group == SCActorGroup.Self ? $" | Customize+ root lift {state.SelfRootHeightOffset:0.000}" : $" | Session height {state.Transform.Height.Baseline:0.000} | Added {(state.Transform.Height.Owned ? state.Transform.Height.LastWritten - state.Transform.Height.Baseline : 0f):0.000}") +
                (state.Transform.ScaleConflict ? " | Scale paused: external change" : "") +
                (state.Transform.Height.Conflict ? " | Height paused: external change" : ""));
        }
        return lines.Count == 0 ? "No captured model." : string.Join("\n", lines);
    }

    public void ToggleConfigUi() => ConfigWindow.Toggle();
}
