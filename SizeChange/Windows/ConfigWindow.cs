using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Interface.ImGuiFileDialog;

namespace SizeChange.Windows;

public class ConfigWindow : Window, IDisposable
{
    private readonly FileDialogManager profileDialogs = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<SCActorGroup, string> profileFileStatus = new();
    private volatile bool profileFileBusy;
    private volatile bool disposed;
    private readonly Plugin plugin;
    private readonly Configuration configuration;
    private string weaponTypeInput = "";
    private string trackedPlayerNameInput = string.Empty;
    private string trackedPlayerInputError = string.Empty;
    private string trackedMonsterNameInput = string.Empty;
    private string trackedMonsterInputError = string.Empty;
    private string growthSoundTestResult = string.Empty;
    private bool growthSoundTestSucceeded;
    private string growthVfxTestResult = string.Empty;
    private bool growthVfxTestSucceeded;
    private string growthAnimationTestResult = string.Empty;
    private bool growthAnimationTestSucceeded;
    private string heartbeatBoneInput = string.Empty;
    private string heartbeatInputError = string.Empty;
    private string emoteSearch = string.Empty;
    private readonly System.Collections.Generic.List<(uint Id, string Name)> emoteChoices = new();
    private readonly System.Collections.Generic.Dictionary<string, string> drainNameInputs = new();

    public ConfigWindow(Plugin plugin) : base("SizeChange Config")
    {
        SizeCondition = ImGuiCond.Always;
        this.plugin = plugin;
        configuration = plugin.Configuration;
        configuration.EnsureValid();
    }

    public void Dispose() { disposed = true; profileDialogs.Reset(); }

    public override void Draw()
    {
        profileDialogs.Draw();
        bool enabled = configuration.Enable;
        if (ImGui.Checkbox("Enable SizeChange", ref enabled))
        {
            configuration.Enable = enabled;
            configuration.Save();
        }

        if (ImGui.BeginTabBar("SizeChangeTargetProfiles"))
        {
            DrawSelfTab();
            DrawPlayerTab();
            DrawMonsterTab();
            ImGui.EndTabBar();
        }

        ImGui.Separator();
        ImGui.Text("This plugin is disabled in PvP.");
    }

    private void DrawProfileFiles(SCActorGroup group)
    {
        ImGui.PushID("profile-files-" + group);
        ImGui.BeginDisabled(profileFileBusy);
        if (ImGui.Button("Import JSON"))
            profileDialogs.OpenFileDialog("Import " + ProfileSettingsFile.Name(group), ".json", (ok, path) =>
            {
                if (!ok || disposed) return;
                try
                {
                    var imported = ProfileSettingsFile.Read(path, group);
                    profileFileBusy = true;
                    _ = ApplyImportedProfile(imported, group);
                }
                catch (Exception ex) { profileFileStatus[group] = "Import failed: " + ex.Message; }
            });
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Imports this tab. Self and Added Players exchange growth and bone settings. Imports to/from Monsters transfer shared growth settings only. Cross-tab imports keep destination names and enable switches. Resets live growth and preview.");
        ImGui.SameLine();
        if (ImGui.Button("Export JSON"))
            profileDialogs.SaveFileDialog("Export " + ProfileSettingsFile.Name(group), ".json",
                "SizeChange-" + ProfileSettingsFile.Name(group), ".json", (ok, path) =>
                {
                    if (!ok || disposed) return;
                    try { ProfileSettingsFile.Capture(configuration, group).Write(path); profileFileStatus[group] = "Exported."; }
                    catch (Exception ex) { profileFileStatus[group] = "Export failed: " + ex.Message; }
                });
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("All settings for this tab, including names, duty overrides and effect paths. Does not include game assets or live growth.");
        ImGui.EndDisabled();
        if (profileFileStatus.TryGetValue(group, out var status)) ImGui.TextWrapped(status);
        ImGui.PopID();
    }

    private async System.Threading.Tasks.Task ApplyImportedProfile(ProfileSettingsFile imported, SCActorGroup group)
    {
        try
        {
            await Plugin.Framework.RunOnFrameworkThread(() =>
            {
                if (disposed) return;
                plugin.ImportProfile(imported, group);
            });
            if (!disposed) profileFileStatus[group] = "Imported.";
        }
        catch (Exception ex) { if (!disposed) profileFileStatus[group] = "Import failed: " + ex.Message; }
        finally { profileFileBusy = false; }
    }

    private void DrawSelfTab()
    {
        if (!ImGui.BeginTabItem("Your Character")) return;
        DrawProfileFiles(SCActorGroup.Self);

        bool affectSelf = configuration.AffectSelf;
        string localPlayerName =
            Plugin.ObjectTable.LocalPlayer?.Name.TextValue ?? "Not logged in";
        if (ImGui.Checkbox($"Enable for Self ({localPlayerName})", ref affectSelf))
        {
            configuration.AffectSelf = affectSelf;
            configuration.Save();
        }

        DrawGrowthPreview(configuration.SelfSettings, SCActorGroup.Self);

        float flatHeightOffset = configuration.SelfFlatHeightOffset;
        if (ImGui.DragFloat("Base Height Offset##self", ref flatHeightOffset, 0.01f, 0f, 100f, "%.3f"))
        {
            configuration.SelfFlatHeightOffset = flatHeightOffset;
            configuration.Save();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Adds to Customize+ base-profile root Y. Requires Customize+. 0 = off.");

        DrawGrowthSettings(configuration.SelfSettings, "self");
        DrawBoneHeartbeat();
        DrawOutgoingBlendSync();
        DrawSelfWeaponFollow();
        if (ImGui.TreeNode("Transform Values##self"))
        {
            ImGui.TextWrapped(plugin.TransformDiagnostics(SCActorGroup.Self));
            if (ImGui.Button("Recheck Baseline##self")) plugin.RecheckBaselines(SCActorGroup.Self);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Resumes tracking from the current model. Keeps session originals and earned/pending growth.");
            ImGui.TreePop();
        }
        if (ImGui.Button("Reset Self Settings"))
        {
            configuration.SelfFlatHeightOffset = 0f;
            plugin.GetPreview(SCActorGroup.Self).Enabled = false;
            configuration.SelfSettings = GrowthSettings.Defaults();
            configuration.SelfBoneHeartbeat = new BoneHeartbeatSettings();
            configuration.SelfProfileSync = new OutgoingBlendSyncSettings();
            configuration.SelfWeaponFollow = new SelfWeaponFollowSettings();
            plugin.OutgoingBlendSync.ClearSnapshot();
            configuration.Save();
        }

        ImGui.EndTabItem();
    }

    private void DrawSelfWeaponFollow(bool addedPlayers = false)
    {
        if (!ImGui.CollapsingHeader("Weapon Attachment (Test)")) return;
        var weaponSettings = addedPlayers ? configuration.PlayerWeaponFollow : configuration.SelfWeaponFollow;
        bool enabled = weaponSettings.Enabled;
        if (ImGui.Checkbox(addedPlayers ? "Follow listed players' hands" : "Follow Self hands", ref enabled))
        {
            weaponSettings.Enabled = enabled;
            configuration.Save();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Drawn weapons follow Customize+ hands locally. Only actors enabled in this tab. Does not edit .atch files or send weapon changes over sync. Turn off to restore owned changes.");
        ImGui.PushID(addedPlayers ? "players-weapon-adjustment" : "self-weapon-adjustment");
        bool changed = false;
        if (ImGui.BeginCombo("Weapon type", WeaponAtchTypes.Label(weaponTypeInput)))
        {
            foreach (var choice in WeaponAtchTypes.Known)
                if (ImGui.Selectable(WeaponAtchTypes.Label(choice.Code), weaponTypeInput == choice.Code))
                    weaponTypeInput = choice.Code;
            ImGui.EndCombo();
        }
        ImGui.InputText("ATCH code", ref weaponTypeInput, 5);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Exact 3–4 character ATCH moniker. Draw your weapon and open Diagnostics to see detected codes.");
        string code = weaponTypeInput.Trim().ToLowerInvariant();
        bool duplicate = weaponSettings.Types.Exists(r => r != null && r.Type == code);
        ImGui.BeginDisabled(WeaponAtchTypes.Encode(code) == 0 || duplicate);
        if (ImGui.Button("+ Add type"))
        {
            weaponSettings.Types.Add(new() { Type = code });
            changed = true;
        }
        ImGui.EndDisabled();
        if (duplicate) { ImGui.SameLine(); ImGui.TextDisabled("Already added"); }
        int remove = -1;
        for (int i = 0; i < weaponSettings.Types.Count; i++)
        {
            var rule = weaponSettings.Types[i];
            if (rule == null) continue;
            ImGui.PushID(i);
            bool ruleEnabled = rule.Enabled;
            if (ImGui.Checkbox("##enabled", ref ruleEnabled)) { rule.Enabled = ruleEnabled; changed = true; }
            ImGui.SameLine();
            bool open = ImGui.TreeNode(WeaponAtchTypes.Label(rule.Type));
            if (open)
            {
                var adjustment = rule.Adjustment;
                float roll = adjustment.Roll, pitch = adjustment.Pitch, yaw = adjustment.Yaw, scale = adjustment.Scale;
                if (ImGui.InputFloat("Roll (deg)", ref roll, 0, 0, "%.3f")) { adjustment.Roll = roll; changed = true; }
                if (ImGui.InputFloat("Pitch (deg)", ref pitch, 0, 0, "%.3f")) { adjustment.Pitch = pitch; changed = true; }
                if (ImGui.InputFloat("Yaw (deg)", ref yaw, 0, 0, "%.3f")) { adjustment.Yaw = yaw; changed = true; }
                if (ImGui.InputFloat("Scale (x)", ref scale, 0, 0, "%.3f")) { adjustment.Scale = scale; changed = true; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Multiplier on normal weapon scale, 0.01–20. Applied once. Only this exact ATCH type in this tab.");
                if (ImGui.Button("Reset")) { rule.Adjustment = new(); changed = true; }
                ImGui.SameLine();
                if (ImGui.Button("Remove")) remove = i;
                if (!weaponSettings.OneHanded.Snapshot.Neutral || !weaponSettings.TwoHanded.Snapshot.Neutral)
                {
                    if (ImGui.Button("Copy old 1H")) { rule.Adjustment = CopyWeaponAdjustment(weaponSettings.OneHanded); changed = true; }
                    ImGui.SameLine();
                    if (ImGui.Button("Copy old 2H")) { rule.Adjustment = CopyWeaponAdjustment(weaponSettings.TwoHanded); changed = true; }
                }
                ImGui.TreePop();
            }
            ImGui.PopID();
        }
        if (remove >= 0) { weaponSettings.Types.RemoveAt(remove); changed = true; }
        if (weaponSettings.Types.Count == 0) ImGui.TextDisabled("No type adjustments. Hand following only.");
        if (changed) { weaponSettings.Validate(); configuration.Save(); }
        ImGui.PopID();
        ImGui.TextWrapped(enabled ? plugin.WeaponFollow.Status : "Off");
        if (enabled)
        {
            if (ImGui.TreeNode("Diagnostics##weapons"))
            {
                ImGui.TextUnformatted(plugin.WeaponFollow.Counters);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Shared Self/Added Players counters. No frame history is stored or logged.");
                ImGui.TextUnformatted(plugin.WeaponFollow.TargetDiagnostics);
                if (ImGui.Button("Retry##weapons")) plugin.WeaponFollow.Retry();
                ImGui.TreePop();
            }
        }
    }

    private static SelfWeaponAdjustment CopyWeaponAdjustment(SelfWeaponAdjustment value) => new()
    { Roll = value.Roll, Pitch = value.Pitch, Yaw = value.Yaw, Scale = value.Scale };

    private void DrawGrowthPreview(GrowthSettings settings, SCActorGroup group)
    {
        ImGui.PushID("growth-preview-" + group);
        var preview = plugin.GetPreview(group);
        bool enabled = preview.Enabled;
        if (ImGui.Checkbox("Preview Growth", ref enabled)) preview.Enabled = enabled;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Fake hits. Out of combat. Actual HP unchanged.");
        if (preview.Enabled)
        {
            float percent = settings.PreviewHitPercent;
            if (ImGui.SliderFloat("Fake Hit (% HP)", ref percent, 0f, 100f, "%.1f%%"))
            {
                settings.PreviewHitPercent = percent;
                configuration.Save();
            }
            float interval = settings.PreviewHitIntervalSeconds;
            if (ImGui.SliderFloat("Hit Interval (s)", ref interval, 0.1f, 10f, "%.2f"))
            {
                settings.PreviewHitIntervalSeconds = interval;
                configuration.Save();
            }
        }
        ImGui.PopID();
    }

    private void DrawOutgoingBlendSync()
    {
        if (!ImGui.CollapsingHeader("Blend Sync (Test)")) return;
        var sync = plugin.OutgoingBlendSync;
        bool enabled = configuration.SelfProfileSync.Enabled;
        if (ImGui.Checkbox("Share captured blend via Lightless", ref enabled))
        {
            configuration.SelfProfileSync.Enabled = enabled;
            sync.ClearSnapshot();
            configuration.Save();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Captures one fixed Customize+ appearance for Lightless's normal outgoing reads. Includes current bone effects and root height; excludes game draw scale, VFX and sound. Your saved profiles stay untouched. No automatic sync requests.");
        ImGui.TextWrapped(sync.Status);
        if (!enabled) return;
        ImGui.BeginDisabled(!sync.Installed);
        if (ImGui.Button("Capture Current Blend")) sync.RequestCapture();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Requires an active Self profile blend. Captures on the next frame, then stays frozen until you capture again. Trigger an outgoing Lightless refresh after capture. If resync reuses cached data and Served stays unchanged, change a visible equipment piece to trigger a fresh appearance read.");
        ImGui.SameLine();
        if (ImGui.Button("Clear Snapshot")) sync.ClearSnapshot();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Returns future Lightless reads to normal. Resync in Lightless to restore the normal appearance for receivers too.");
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Retry##outgoing-blend")) sync.Retry();
        if (ImGui.Button("Copy Diagnostics##outgoing-blend")) ImGui.SetClipboardText(sync.Diagnostics);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Copies the loaded Lightless version, observed method signatures and failure reason. Available even when capture is disabled. No profile contents or player details.");
        if (ImGui.TreeNode("Compatibility Details##outgoing-blend"))
        {
            ImGui.TextWrapped(sync.CompatibilityDetails);
            ImGui.TreePop();
        }
        ImGui.TextWrapped(sync.CaptureStatus);
        ImGui.TextUnformatted(sync.Counters);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Served confirms that Lightless read a snapshot, not that the server delivered it. Last snapshot identifies the revision it read. " + sync.RuntimeVersion);
    }

    private void DrawBoneHeartbeat(bool addedPlayers = false)
    {
        if (!ImGui.CollapsingHeader("Bones & Heartbeat")) return;
        if (addedPlayers && configuration.PlayerProfileHeight.Enabled && configuration.PlayerProfileHeight.FollowIncomingAppearance)
        {
            ImGui.TextDisabled("Following incoming appearance");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Local bone, blend, jaw and root-height layers are bypassed for selected synced players. Disable Follow Incoming Appearance above to edit these settings.");
            return;
        }
        ImGui.PushID(addedPlayers ? "player-bones" : "self-bones");
        var settings = addedPlayers ? configuration.PlayerBoneHeartbeat : configuration.SelfBoneHeartbeat;
        bool enabled = settings.Enabled;
        if (ImGui.Checkbox("Enable Bone Heartbeat", ref enabled))
        {
            settings.Enabled = enabled;
            configuration.Save();
        }
        int mode = (int)settings.Mode;
        if (ImGui.Combo("Pulse When", ref mode, "While growth accumulates\0Always\0"))
        {
            settings.Mode = (BoneHeartbeatMode)mode;
            configuration.Save();
        }

        if (addedPlayers)
        {
            ImGui.TextDisabled(settings.Blend.Enabled && settings.BaseProfileId != Guid.Empty ? "Base: selected blend profile" : "Base: intercepted profile");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Enable profile interception and select each player above. Their synced profile stays the baseline.");
        }
        else
        {
            if (ImGui.Button("Refresh Profiles")) plugin.BoneHeartbeat.RefreshProfiles();
            ImGui.SameLine();
            if (ImGui.Button("Reload / Retry")) plugin.BoneHeartbeat.Retry();
            string profileLabel = settings.BaseProfileId == Guid.Empty
                ? "Active profile (Auto)" : settings.BaseProfileId.ToString();
            foreach (var profile in plugin.BoneHeartbeat.Profiles)
                if (profile.Id == settings.BaseProfileId) profileLabel = profile.Name;
            if (ImGui.BeginCombo("Base Profile", profileLabel))
            {
                if (ImGui.Selectable("Active profile (Auto)", settings.BaseProfileId == Guid.Empty))
                {
                    settings.BaseProfileId = Guid.Empty;
                    configuration.Save();
                }
                foreach (var profile in plugin.BoneHeartbeat.Profiles)
                {
                    if (ImGui.Selectable($"{profile.Name}##{profile.Id}", settings.BaseProfileId == profile.Id))
                    {
                        settings.BaseProfileId = profile.Id;
                        configuration.Save();
                    }
                }
                ImGui.EndCombo();
            }

        }

        DrawProfileBlend(settings, addedPlayers);

        float bpm = settings.BeatsPerMinute;
        if (ImGui.SliderFloat("Heartbeat BPM", ref bpm, 30f, 180f, "%.0f"))
        {
            settings.BeatsPerMinute = bpm;
            settings.MaximumBeatsPerMinute = Math.Max(bpm, settings.MaximumBeatsPerMinute);
            configuration.Save();
        }
        bool damageBpm = settings.DamageDrivenBpm;
        if (ImGui.Checkbox("Damage BPM", ref damageBpm))
        {
            settings.DamageDrivenBpm = damageBpm;
            configuration.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Pending damage raises BPM. Maximum HP Loss Counted Per Trigger sets the full-speed threshold.");
        if (settings.DamageDrivenBpm)
        {
            float maximumBpm = settings.MaximumBeatsPerMinute;
            if (ImGui.SliderFloat("Maximum BPM", ref maximumBpm, settings.BeatsPerMinute, 180f, "%.0f"))
            {
                settings.MaximumBeatsPerMinute = maximumBpm;
                configuration.Save();
            }
        }
        float strength = settings.Strength;
        if (ImGui.SliderFloat("Pulse Strength", ref strength, 0f, 5f, "%.2fx"))
        {
            settings.Strength = strength;
            configuration.Save();
        }

        DrawBoneThrob(settings.Throb);
        DrawJawBreathing(settings.Jaw);
        DrawHeartbeatSound(settings.Sound, addedPlayers);
        DrawHeartbeatChains(settings);
        DrawBoneGrowthChains(settings);
        if (ImGui.TreeNode("Custom Bones (Overrides)"))
        {
            bool customGrowth = settings.CustomGrowthEnabled;
            if (ImGui.Checkbox("Size-Driven Growth##custom-bones", ref customGrowth))
            {
                settings.CustomGrowthEnabled = customGrowth;
                configuration.Save();
            }
            bool add = ImGui.InputText("Bone Name", ref heartbeatBoneInput, 128, ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.SameLine();
            add |= ImGui.Button("Add Bone");
            if (add)
            {
                string name = heartbeatBoneInput.Trim();
                if (name.Length == 0) heartbeatInputError = "Enter a JP bone name.";
                else if (name.Equals("n_root", StringComparison.OrdinalIgnoreCase))
                    heartbeatInputError = "n_root is reserved.";
                else if (settings.Bones.Exists(bone => bone.Name == name)) heartbeatInputError = "Bone already listed.";
                else
                {
                    settings.Bones.Add(new HeartbeatBone { Name = name, GrowthPerScale = settings.CustomGrowthPerScale, GrowthLimit = settings.CustomGrowthLimit });
                    heartbeatBoneInput = string.Empty;
                    heartbeatInputError = string.Empty;
                    configuration.Save();
                }
            }
            if (heartbeatInputError.Length > 0) ImGui.TextWrapped(heartbeatInputError);
            for (int i = 0; i < settings.Bones.Count; i++)
            {
                var bone = settings.Bones[i];
                ImGui.PushID(bone.Name);
                bool open = ImGui.TreeNode(bone.Name);
                ImGui.SameLine();
                bool remove = ImGui.SmallButton("Remove");
                if (open)
                {
                    ImGui.TextDisabled("Heartbeat pulse");
                    float amount = bone.Strength;
                    if (ImGui.DragFloat("Pulse Amount", ref amount, 0.005f, 0f, 5f, "%.3f"))
                    { bone.Strength = Math.Clamp(amount, 0f, 5f); configuration.Save(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Extra scale during each heartbeat, for this bone only.");
                    ImGui.Separator();
                    ImGui.TextDisabled("Size-driven growth");
                    ImGui.BeginDisabled(!settings.CustomGrowthEnabled);
                    float rate = bone.GrowthPerScale ?? settings.CustomGrowthPerScale;
                    if (ImGui.DragFloat("Growth per 1x", ref rate, 0.005f, 0f, 5f, "%.3f"))
                    { bone.GrowthPerScale = Math.Clamp(rate, 0f, 5f); configuration.Save(); }
                    float limit = bone.GrowthLimit ?? settings.CustomGrowthLimit;
                    if (ImGui.DragFloat("Maximum Growth", ref limit, 0.005f, 0f, 5f, "%.3f"))
                    { bone.GrowthLimit = Math.Clamp(limit, 0f, 5f); configuration.Save(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Maximum extra scale for this bone. Overrides its chain's size-driven change; pulse stays additive.");
                    ImGui.EndDisabled();
                    ImGui.TreePop();
                }
                ImGui.PopID();
                if (remove)
                {
                    settings.Bones.RemoveAt(i--);
                    configuration.Save();
                }
            }
            ImGui.TreePop();
        }
        ImGui.TextWrapped(addedPlayers ? plugin.PlayerProfileHeight.Status : plugin.BoneHeartbeat.Status);
        ImGui.PopID();
        ImGui.Separator();
    }

    private void DrawBoneThrob(BoneThrobSettings settings)
    {
        if (!ImGui.TreeNode("Erection Throb")) return;
        bool enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled", ref enabled)) { settings.Enabled = enabled; configuration.Save(); }
        string name = settings.Root;
        if (ImGui.InputText("Root bone", ref name, 128)) { settings.Root = name.Trim(); configuration.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Exact skeleton bone name. Customize+ carries the motion to its descendants.");
        if (settings.Enabled && !settings.Active && (settings.Root.Length == 0 || settings.Root.Equals("n_root", StringComparison.OrdinalIgnoreCase)))
            ImGui.TextDisabled("Choose a branch bone.");
        int axis = settings.Axis;
        if (ImGui.Combo("Bob axis", ref axis, "X\0Y\0Z\0")) { settings.Axis = axis; configuration.Save(); }
        float angle = settings.Degrees, swell = settings.SwellPercent, bpm = settings.Bpm;
        if (ImGui.SliderFloat("Bob angle", ref angle, -20, 20, "%.1f deg")) { settings.Degrees = angle; configuration.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Use a negative angle to reverse the bob. Existing root-only rotation stays root-only.");
        if (ImGui.SliderFloat("Chain swell", ref swell, 0, 20, "%.1f%%")) { settings.SwellPercent = swell; configuration.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Peak scale above the current shape. A root-only translation can restrict the effect to the root.");
        if (ImGui.SliderFloat("Tempo", ref bpm, 30, 150, "%.0f BPM")) { settings.Bpm = bpm; configuration.Save(); }
        ImGui.TreePop();
    }

    private void DrawJawBreathing(JawBreathingSettings settings)
    {
        if (!ImGui.TreeNode("Jaw Breathing")) return;
        bool enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled##jaw", ref enabled)) { settings.Enabled = enabled; configuration.Save(); }
        int mode = (int)settings.Mode;
        if (ImGui.Combo("When##jaw", ref mode, "Always\0During Growth\0"))
        { settings.Mode = (JawBreathingMode)mode; configuration.Save(); }
        float speed = settings.BreathsPerMinute;
        if (ImGui.SliderFloat("Motion Speed##jaw", ref speed, 2f, 60f, "%.1f /min"))
        { settings.BreathsPerMinute = speed; configuration.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Opening and closing speed, excluding the pause.");
        float holdOpen = settings.HoldOpenSeconds;
        if (ImGui.SliderFloat("Open Hold (s)##jaw", ref holdOpen, 0f, 10f, "%.2f"))
        { settings.HoldOpenSeconds = holdOpen; configuration.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Wait fully open before closing.");
        float pause = settings.PauseSeconds;
        if (ImGui.SliderFloat("Closed Hold (s)##jaw", ref pause, 0f, 10f, "%.2f"))
        { settings.PauseSeconds = pause; configuration.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Hold the original closed position between cycles. Zero disables the pause.");
        float angle = settings.OpeningDegrees;
        if (ImGui.SliderFloat("Jaw Opening", ref angle, 0f, 45f, "%.1f deg"))
        { settings.OpeningDegrees = angle; configuration.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Opens along negative Z; returns to baseline.");
        ImGui.TreePop();
    }

    private void DrawHeartbeatSound(HeartbeatSoundSettings settings, bool addedPlayers)
    {
        if (!ImGui.TreeNode("Pulse Sound")) return;
        bool enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled##pulse-sound", ref enabled))
        {
            settings.Enabled = enabled;
            configuration.Save();
        }
        bool sizeRate = settings.SizeDrivenRate;
        if (ImGui.Checkbox("Lower Pitch With Size", ref sizeRate))
        {
            settings.SizeDrivenRate = sizeRate;
            configuration.Save();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Slows sound playback as settled size grows. Also lengthens the sound.");
        if (settings.SizeDrivenRate)
        {
            float drop = settings.RateDropPerScale;
            if (ImGui.SliderFloat("Rate Drop per 1x", ref drop, 0f, 1f, "%.2f"))
            { settings.RateDropPerScale = drop; configuration.Save(); }
            float minimum = settings.MinimumRate;
            if (ImGui.SliderFloat("Minimum Rate", ref minimum, 0.1f, 1f, "%.2fx"))
            { settings.MinimumRate = minimum; configuration.Save(); }
        }
        bool sizeVolume = settings.SizeDrivenVolume;
        if (ImGui.Checkbox("Louder With Size##pulse", ref sizeVolume))
        { settings.SizeDrivenVolume = sizeVolume; configuration.Save(); }
        if (settings.SizeDrivenVolume)
        {
            float gain = settings.VolumeGainPerScale;
            if (ImGui.SliderFloat("Volume Gain per 1x##pulse", ref gain, 0f, 20f, "%.2fx"))
            { settings.VolumeGainPerScale = gain; configuration.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Fraction of base volume added per extra 1x size. 0.25 adds 25%.");
            float maximum = settings.MaximumSizeVolume;
            if (ImGui.SliderFloat("Maximum Volume##pulse", ref maximum, 0f, 20f, "%.2fx"))
            { settings.MaximumSizeVolume = maximum; configuration.Save(); }
        }
        bool loop = settings.Loop;
        if (ImGui.Checkbox("Loop##pulse-sound", ref loop))
        {
            settings.Loop = loop;
            configuration.Save();
        }
        if (!settings.Loop)
        {
            DrawHeartbeatSoundSlot("First Beat", settings.FirstBeat);
            DrawHeartbeatSoundSlot("Second Beat", settings.SecondBeat);
        }
        else
        {
            // Keep the loop's persisted fields independent from both hit slots.
            var loopSlot = new HeartbeatSoundSlot { Path = settings.Path, Index = settings.Index, Volume = settings.Volume };
            if (DrawHeartbeatSoundSlot("Loop SCD", loopSlot, false))
            {
                settings.Path = loopSlot.Path;
                settings.Index = loopSlot.Index;
                settings.Volume = loopSlot.Volume;
                configuration.Save();
            }
            float fadeIn = settings.FadeInSeconds;
            if (ImGui.SliderFloat("Fade In (s)##pulse-sound", ref fadeIn, 0f, 10f, "%.2f"))
            {
                settings.FadeInSeconds = fadeIn;
                configuration.Save();
            }
            float fadeOut = settings.FadeOutSeconds;
            if (ImGui.SliderFloat("Fade Out (s)##pulse-sound", ref fadeOut, 0f, 10f, "%.2f"))
            {
                settings.FadeOutSeconds = fadeOut;
                configuration.Save();
            }
        }
        if (ImGui.Button("Retry##pulse-sound"))
        { if (addedPlayers) plugin.PlayerEffects.RetrySounds(); else plugin.HeartbeatSound.Retry(); }
        string soundStatus = addedPlayers ? plugin.PlayerEffects.SoundStatus : plugin.HeartbeatSound.Status;
        if (soundStatus.Length > 0) ImGui.TextWrapped(soundStatus);
        ImGui.TreePop();
    }

    private bool DrawHeartbeatSoundSlot(string label, HeartbeatSoundSlot slot, bool save = true)
    {
        ImGui.PushID(label);
        ImGui.TextUnformatted(label);
        bool changed = false;
        string path = slot.Path;
        if (ImGui.InputText("SCD Path", ref path, 256)) { slot.Path = path; changed = true; }
        int index = slot.Index;
        if (ImGui.InputInt("Index", ref index)) { slot.Index = Math.Max(0, index); changed = true; }
        float volume = slot.Volume;
        if (ImGui.SliderFloat("Volume", ref volume, 0f, HeartbeatSoundSlot.MaximumVolume, "%.2fx")) { slot.Volume = volume; changed = true; }
        if (changed && save) configuration.Save();
        ImGui.PopID();
        return changed;
    }

    private void DrawBoneGrowthChains(BoneHeartbeatSettings settings)
    {
        if (!ImGui.TreeNode("Size-Driven Bone Growth")) return;
        foreach (var definition in HeartbeatChains.All)
        {
            ImGui.PushID("growth-chain-" + definition.Id);
            var chain = settings.Chains.Find(x => x.Id == definition.Id);
            bool enabled = chain?.GrowthEnabled ?? false;
            if (ImGui.Checkbox(definition.Label, ref enabled))
            {
                if (chain == null)
                {
                    chain = new HeartbeatChainSettings { Id = definition.Id };
                    settings.Chains.Add(chain);
                }
                chain.GrowthEnabled = enabled;
                configuration.Save();
            }
            if (chain != null && chain.GrowthEnabled)
            {
                if (definition.Id is "clavicles" or "torso")
                {
                    bool full = chain.FullGrowthChain;
                    if (ImGui.Checkbox("Full Chain", ref full))
                    { chain.FullGrowthChain = full; configuration.Save(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(definition.Id == "clavicles"
                        ? "Also grows wrists, hands and fingers. Pulse membership stays unchanged."
                        : "Also grows the pelvis, through all three spine bones. Pulse membership stays unchanged.");
                }
                bool inverse = definition.Id == "neck" && chain.InverseGrowth;
                if (definition.Id == "neck")
                {
                    if (ImGui.Checkbox("Shrink With Size", ref inverse))
                    { chain.InverseGrowth = inverse; configuration.Save(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Subtracts scale from neck and head as settled size increases. Returns to the saved profile at normal size. Heartbeat remains additive.");
                }
                float rate = chain.GrowthPerScale;
                if (ImGui.DragFloat(inverse ? "Shrink per 1x" : "Growth per 1x", ref rate, 0.005f, 0f, 5f, "%.3f"))
                {
                    chain.GrowthPerScale = Math.Clamp(rate, 0f, 5f);
                    configuration.Save();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(inverse ? "Scale subtracted per extra 1x settled size. Excludes overshoot." : "Added bone scale per extra 1x settled size. Excludes overshoot.");
                float limit = chain.GrowthLimit;
                if (ImGui.DragFloat(inverse ? "Maximum Shrink" : "Growth Limit", ref limit, 0.005f, 0f, 5f, "%.3f"))
                {
                    chain.GrowthLimit = Math.Clamp(limit, 0f, 5f);
                    configuration.Save();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(inverse ? "Maximum scale subtraction per bone. Positive axes stop at 0.01; heartbeat is added on top." : "Maximum added scale per bone. Heartbeat pulses are added on top.");
            }
            ImGui.PopID();
        }
        ImGui.TreePop();
    }

    private void DrawHeartbeatChains(BoneHeartbeatSettings settings)
    {
        int selected = settings.Chains.FindAll(chain => chain.Enabled).Count;
        if (ImGui.BeginCombo("Bone Chains", selected == 0 ? "Select chains..." : $"{selected} selected"))
        {
            foreach (var definition in HeartbeatChains.All)
            {
                var chain = settings.Chains.Find(x => x.Id == definition.Id);
                bool active = chain?.Enabled ?? false;
                if (ImGui.Checkbox(definition.Label, ref active))
                {
                    if (chain == null)
                    {
                        chain = new HeartbeatChainSettings { Id = definition.Id };
                        settings.Chains.Add(chain);
                    }
                    chain.Enabled = active;
                    configuration.Save();
                }
            }
            ImGui.EndCombo();
        }
        foreach (var definition in HeartbeatChains.All)
        {
            var chain = settings.Chains.Find(x => x.Id == definition.Id);
            if (chain == null || !chain.Enabled) continue;
            ImGui.PushID("heartbeat-chain-" + definition.Id);
            if (!ImGui.TreeNode(definition.Label)) { ImGui.PopID(); continue; }
            float amount = chain.Strength;
            if (ImGui.DragFloat("Additive Scale", ref amount, 0.005f, 0f, 5f, "%.3f"))
            {
                chain.Strength = Math.Clamp(amount, 0f, 5f);
                configuration.Save();
            }
            if (definition.Bones.Length > 1)
            {
                bool stagger = chain.Stagger;
                if (ImGui.Checkbox("Stagger", ref stagger))
                {
                    chain.Stagger = stagger;
                    configuration.Save();
                }
                if (chain.Stagger)
                {
                    float delay = chain.DelayPercent;
                    if (ImGui.SliderFloat("Delay per bone (% cycle)", ref delay, 0f, 10f, "%.1f%%"))
                    {
                        chain.DelayPercent = Math.Clamp(delay, 0f, 10f);
                        configuration.Save();
                    }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{600f * chain.DelayPercent / settings.BeatsPerMinute:0.0} ms per step at base BPM.");
                }
            }

            if (ImGui.TreeNode("Bone Order"))
            {
                foreach (var bone in definition.Bones)
                {
                    var custom = settings.Bones.Find(x => x.Name == bone.Name);
                    string suffix = custom == null ? string.Empty : $" [Override: {custom.Strength:0.###}]";
                    ImGui.TextUnformatted($"Step {bone.Depth}: {bone.Name}{suffix}");
                }
                ImGui.TreePop();
            }
            ImGui.TreePop();
            ImGui.PopID();
        }
    }

    private void DrawPlayerProfileHeight()
    {
        if (!ImGui.CollapsingHeader("Synced Profile Effects##players")) return;
        var settings = configuration.PlayerProfileHeight;
        bool changed = false;
        bool enabled = settings.Enabled;
        if (ImGui.Checkbox("Intercept Incoming Profiles", ref enabled))
        { settings.Enabled = enabled; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Experimental local Customize+ interception for selected Added Players. Keeps Lightless syncing. Applies to incoming temporary profiles from any local caller for these players.");
        if (enabled)
        {
            bool follow = settings.FollowIncomingAppearance;
            if (ImGui.Checkbox("Follow Incoming Appearance", ref follow))
            { settings.FollowIncomingAppearance = follow; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("For selected players below, use incoming Customize+ bone and root values unchanged. Prevents applying a second blend, heartbeat, jaw, bone growth or height offset. Whole-character growth still uses Added Players settings. No target profile is needed locally.");
            ImGui.BeginDisabled(follow);
            float offset = settings.Offset;
            if (ImGui.DragFloat("Base Height Offset", ref offset, 0.01f, 0f, 100f, "%.3f"))
            { settings.Offset = Math.Clamp(offset, 0f, 100f); changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Normal flat root Y. Enabled sitting/emote heights replace this value. Growth height under Shrink & Height remains additional, including overshoot.");
            ImGui.EndDisabled();
            foreach (string name in configuration.TrackedPlayerNames)
            {
                bool selected = settings.Players.Exists(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
                if (ImGui.Checkbox(name + "##profile-height", ref selected))
                {
                    if (selected) settings.Players.Add(name);
                    else settings.Players.RemoveAll(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
                    changed = true;
                }
            }
            if (ImGui.Button("Retry##profile-height")) plugin.PlayerProfileHeight.Retry();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Retry patch installation. For a profile already applied before enabling, request a Lightless reapply/resync. SizeChange never replaces an unknown existing profile.");
        }
        // Save normalizes tracked names in place, so defer it until enumeration ends.
        if (changed) configuration.Save();
        ImGui.TextWrapped(plugin.PlayerProfileHeight.Status);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Captures newly received profiles. Height and bone effects use the saved baseline and preserve its ID. Disabling restores it when still owned.");
        if (settings.Enabled)
        {
            ImGui.TextUnformatted(plugin.PlayerProfileHeight.CallStatus);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(plugin.PlayerProfileHeight.LastCall);
        }
    }

    private void DrawPlayerTab()
    {
        if (!ImGui.BeginTabItem("Added Players")) return;
        DrawProfileFiles(SCActorGroup.Player);
        bool affectPlayers = configuration.AffectPlayers;
        if (ImGui.Checkbox("Enable for Added Players", ref affectPlayers))
        { configuration.AffectPlayers = affectPlayers; configuration.Save(); }

        DrawGrowthPreview(configuration.PlayerSettings, SCActorGroup.Player);
        DrawTrackedPlayers();
        DrawPlayerProfileHeight();
        ImGui.Separator();
        DrawGrowthSettings(configuration.PlayerSettings, "players");
        DrawBoneHeartbeat(true);
        DrawSelfWeaponFollow(true);
        if (ImGui.TreeNode("Transform Values##players"))
        {
            ImGui.TextWrapped(plugin.TransformDiagnostics(SCActorGroup.Player));
            if (ImGui.Button("Recheck Baseline##players")) plugin.RecheckBaselines(SCActorGroup.Player);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Resumes tracking from the current model. Keeps session originals and earned/pending growth.");
            ImGui.TreePop();
        }
        if (ImGui.Button("Reset Player Settings"))
        {
            plugin.GetPreview(SCActorGroup.Player).Enabled = false;
            configuration.PlayerSettings = GrowthSettings.Defaults();
            configuration.PlayerProfileHeight = new();
            configuration.PlayerBoneHeartbeat = new();
            configuration.PlayerWeaponFollow = new();
            configuration.Save();
        }

        ImGui.EndTabItem();
    }

    private void DrawMonsterTab()
    {
        if (!ImGui.BeginTabItem("Added Monsters")) return;
        DrawProfileFiles(SCActorGroup.Monster);

        DrawGrowthPreview(configuration.MonsterSettings, SCActorGroup.Monster);
        DrawTrackedMonsters();
        ImGui.Separator();
        DrawGrowthSettings(configuration.MonsterSettings, "monsters");
        if (ImGui.TreeNode("Transform Values##monsters"))
        {
            ImGui.TextWrapped(plugin.TransformDiagnostics(SCActorGroup.Monster));
            if (ImGui.Button("Recheck Baseline##monsters")) plugin.RecheckBaselines(SCActorGroup.Monster);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Resumes tracking from the current model. Keeps session originals and earned/pending growth.");
            ImGui.TreePop();
        }
        if (ImGui.Button("Reset Monster Settings"))
        {
            plugin.GetPreview(SCActorGroup.Monster).Enabled = false;
            configuration.MonsterSettings = GrowthSettings.Defaults();
            configuration.Save();
        }

        ImGui.EndTabItem();
    }

    private void DrawTrackedPlayers()
    {
        ImGui.Text("Specific Players");

        bool submitted = ImGui.InputText(
            "Character Name@Home World",
            ref trackedPlayerNameInput,
            64,
            ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if (ImGui.Button("Add##player") || submitted)
        {
            AddTrackedPlayer();
        }

        DrawInputError(trackedPlayerInputError);

        if (configuration.TrackedPlayerNames.Count == 0)
        {
            ImGui.TextDisabled("No players added.");
            return;
        }

        for (int index = 0; index < configuration.TrackedPlayerNames.Count; index++)
        {
            ImGui.TextUnformatted(configuration.TrackedPlayerNames[index]);
            ImGui.SameLine();
            if (ImGui.SmallButton($"Remove##tracked-player-remove-{index}"))
            {
                configuration.TrackedPlayerNames.RemoveAt(index);
                configuration.Save();
                plugin.InvalidateTrackedActorCaches();
                index--;
            }
        }
    }

    private void DrawTrackedMonsters()
    {
        ImGui.Text("Specific Monsters");
        ImGui.TextDisabled("Partial names; case-insensitive.");

        bool submitted = ImGui.InputText(
            "Monster Name Filter",
            ref trackedMonsterNameInput,
            128,
            ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if (ImGui.Button("Add##monster") || submitted)
        {
            AddTrackedMonster();
        }

        DrawInputError(trackedMonsterInputError);

        if (configuration.TrackedMonsterNames.Count == 0)
        {
            ImGui.TextDisabled("No monsters added.");
            return;
        }

        for (int index = 0; index < configuration.TrackedMonsterNames.Count; index++)
        {
            string filter = configuration.TrackedMonsterNames[index];
            bool open = ImGui.TreeNode($"{filter}##monster-animation-{index}");
            ImGui.SameLine();
            if (ImGui.SmallButton($"Remove##tracked-monster-remove-{index}"))
            {
                configuration.MonsterAnimations.Remove(filter);
                configuration.TrackedMonsterNames.RemoveAt(index);
                configuration.Save();
                plugin.InvalidateTrackedActorCaches();
                index--;
                if (open) ImGui.TreePop();
                continue;
            }
            if (open)
            {
                DrawMonsterAnimations(filter);
                ImGui.TreePop();
            }
        }
    }

    private void DrawMonsterAnimations(string filter)
    {
        ImGui.PushID(filter);
        if (!configuration.MonsterAnimations.TryGetValue(filter, out var slots))
            configuration.MonsterAnimations[filter] = slots = new();
        bool changed = false;
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            ImGui.PushID(i);
            string path = slot.Path;
            ImGui.SetNextItemWidth(Math.Max(160f, ImGui.GetContentRegionAvail().X - 95f));
            if (ImGui.InputTextWithHint("##path", "Animation .tmb path", ref path, 512)) { slot.Path = path; changed = true; }
            ImGui.SameLine(); float seconds = slot.DurationSeconds;
            ImGui.SetNextItemWidth(75f);
            if (ImGui.InputFloat("##duration", ref seconds, 0, 0, "%.2f")) { slot.DurationSeconds = seconds; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Seconds to keep the animation override. For idle slots, 0 uses the accumulation hold without an extra time cap. The animation must support looping.");
            bool idle = slot.IsIdle;
            if (ImGui.Checkbox("Is idle", ref idle)) { slot.IsIdle = idle; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Requires accumulation; holds for two accumulator intervals after the last activity. Zero-delay uses two rise + settle cycles. Stationary and out of combat only; resumes after 0.3 seconds of stillness. Duration 0 removes the extra time cap.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Test")) plugin.QueueMonsterAnimationTest(filter, slot);
            ImGui.SameLine(); bool remove = ImGui.SmallButton("X");
            ImGui.PopID();
            if (remove) { slots.RemoveAt(i--); changed = true; }
        }
        ImGui.BeginDisabled(slots.Count >= 32);
        if (ImGui.Button("+ Animation")) { slots.Add(new()); changed = true; }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Stop")) plugin.QueueMonsterAnimationTest(filter, null);
        ImGui.TextWrapped(plugin.MonsterAnimationStatus(filter));
        if (changed) configuration.Save();
        ImGui.PopID();
    }

    private void AddTrackedPlayer()
    {
        string playerIdentity = trackedPlayerNameInput.Trim();
        if (playerIdentity.Length == 0)
        {
            trackedPlayerInputError = "Enter a player as Character Name@Home World.";
            return;
        }

        int separatorIndex = playerIdentity.LastIndexOf('@');
        bool validIdentity = separatorIndex > 0 &&
                             separatorIndex < playerIdentity.Length - 1;
        if (!validIdentity)
        {
            trackedPlayerInputError = "Use the format Character Name@Home World.";
            return;
        }

        bool alreadyTracked = configuration.TrackedPlayerNames.Exists(
            trackedPlayer => string.Equals(
                trackedPlayer,
                playerIdentity,
                StringComparison.OrdinalIgnoreCase));
        if (alreadyTracked)
        {
            trackedPlayerInputError = "That player is already in the list.";
            return;
        }

        configuration.TrackedPlayerNames.Add(playerIdentity);
        configuration.Save();
        plugin.InvalidateTrackedActorCaches();
        trackedPlayerInputError = string.Empty;
        trackedPlayerNameInput = string.Empty;
    }

    private void AddTrackedMonster()
    {
        string monsterName = trackedMonsterNameInput.Trim();
        if (monsterName.Length == 0)
        {
            trackedMonsterInputError = "Enter a monster name filter.";
            return;
        }

        bool alreadyTracked = configuration.TrackedMonsterNames.Exists(
            trackedMonsterName => string.Equals(
                trackedMonsterName,
                monsterName,
                StringComparison.OrdinalIgnoreCase));
        if (alreadyTracked)
        {
            trackedMonsterInputError = "That monster filter is already in the list.";
            return;
        }

        configuration.TrackedMonsterNames.Add(monsterName);
        configuration.Save();
        plugin.InvalidateTrackedActorCaches();
        trackedMonsterInputError = string.Empty;
        trackedMonsterNameInput = string.Empty;
    }

    private static void DrawInputError(string error)
    {
        if (error.Length == 0) return;

        ImGui.TextColored(
            new Vector4(1f, 0.35f, 0.35f, 1f),
            error);
    }

    private void DrawAccumulatingEffects(AccumulatingEffectSettings settings)
    {
        if (!ImGui.CollapsingHeader("Accumulator VFX")) return;
        settings.Validate();
        bool enabled = settings.Enabled;
        if (ImGui.Checkbox("Enable Layers", ref enabled)) { settings.Enabled = enabled; configuration.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Receiver AVFX while growth is pending, from any source. Use looping effects.");
        for (int i = 0; i < settings.Paths.Count; i++)
        {
            ImGui.PushID(i);
            string path = settings.Paths[i];
            if (ImGui.InputText("AVFX", ref path, 512)) { settings.Paths[i] = path; configuration.Save(); }
            ImGui.SameLine();
            bool remove = ImGui.SmallButton("Remove");
            float duration = settings.Durations[i];
            if (ImGui.DragFloat("Repeat Every (s)", ref duration, 0.05f, 0f, 300f, "%.2f"))
            { settings.Durations[i] = Math.Clamp(duration, 0f, 300f); configuration.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("0 keeps the effect active continuously. A positive time removes and restarts this layer while accumulation is active. AVFX may finish naturally sooner.");
            if (remove) { settings.Paths.RemoveAt(i); settings.Durations.RemoveAt(i--); configuration.Save(); }
            ImGui.Separator();
            ImGui.PopID();
        }
        ImGui.BeginDisabled(settings.Paths.Count >= 16);
        if (ImGui.Button("+ Layer")) { settings.Paths.Add(string.Empty); settings.Durations.Add(0f); configuration.Save(); }
        ImGui.EndDisabled();
        bool afterglow = settings.Afterglow;
        if (ImGui.Checkbox("Afterglow", ref afterglow)) { settings.Afterglow = afterglow; configuration.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Pauses ambient shrink in and out of combat while active. Also keeps effects and enabled bone heartbeat active. Adds no growth.");
        if (afterglow)
        {
            float seconds = settings.AfterglowSeconds;
            if (ImGui.DragFloat("Afterglow (s)", ref seconds, 0.1f, 0f, 60f, "%.1f"))
            { settings.AfterglowSeconds = seconds; configuration.Save(); }
        }
    }

    private void DrawDigestion(DigestionSettings settings, string id)
    {
        ImGui.PushID("digestion-" + id);
        if (ImGui.CollapsingHeader($"Digestion Reserve##{id}"))
        {
            bool enabled = settings.Enabled;
            if (ImGui.Checkbox("Enabled", ref enabled)) { settings.Enabled = enabled; configuration.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Stores bonus crystal/size-drain growth and configured exceptional reserve fills. Its balance drives continuous percentage growth of current settled size: reserve 0.1 means a 10%/s instantaneous rate, compounded continuously. Overshoot is excluded. Digestion only reduces the reserve balance. Growth follows the reserve's Ignore Size Limit option, including exceptional reserve fills. Disabling clears it.");
            if (enabled)
            {
                bool ignoreLimit = settings.IgnoreSizeLimit;
                if (ImGui.Checkbox("Ignore Size Limit", ref ignoreLimit))
                { settings.IgnoreSizeLimit = ignoreLimit; configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Applies to continuous reserve growth, including exceptional reserve fills. Off: stops adding size at Size Limit. On: can grow beyond it. Existing earned size still shrinks normally.");
                float fullAt = settings.MaximumReserve;
                if (ImGui.InputFloat("Full Reserve Reference", ref fullAt, 0, 0, "%.3f"))
                { settings.MaximumReserve = fullAt; settings.Validate(); configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Amount counted as 1x full for exceptional reserve bonuses and maximum reserve-bone appearance. Not a storage cap: the reserve can exceed it. Formerly Full Appearance At.");
                float percent = settings.StoredPercent;
                if (ImGui.SliderFloat("Bonus Stored", ref percent, 0f, 500f, "%.1f%%"))
                { settings.StoredPercent = percent; configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Bonus at Balance Point. Smaller HP hits receive the extra boost below; larger contributions taper to zero. Original growth is unchanged. Zero stops these ordinary deposits. Applies only to crystal and size-drain hits; exceptional reserve fills are separate.");
                float lowHpBoost = settings.LowHpDepositBoost;
                if (ImGui.InputFloat("0.00001% HP Boost", ref lowHpBoost, 0f, 0f, "%.3f x"))
                { settings.LowHpDepositBoost = lowHpBoost; settings.Validate(); configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Multiplies Bonus Stored for a 0.00001% HP hit, fading smoothly to 1x at Balance Point. Smaller positive hits retain this boost; zero adds nothing. 10x with 50% Bonus Stored means 500% at the low-HP anchor. Balance/cutoff take precedence; 1x disables the extra boost.");
                float balancePoint = settings.DepositBalancePoint;
                if (ImGui.InputFloat("Balance Point", ref balancePoint, 0f, 0f, "%.6f"))
                {
                    settings.DepositBalancePoint = float.IsFinite(balancePoint) ? Math.Clamp(balancePoint, 0.000001f, 10000f) : 0.1f;
                    settings.Validate();
                    configuration.Save();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Original growth per contribution, not HP damage. At this point the reservoir multiplier is 1x before Bonus Stored. Above it, deposits decrease smoothly to zero.");
                float cutoff = settings.DepositCutoff;
                if (ImGui.InputFloat("Zero Deposit At", ref cutoff, 0f, 0f, "%.6f"))
                {
                    settings.DepositCutoff = cutoff;
                    settings.Validate();
                    configuration.Save();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Ordinary contributions at or above this add zero to the reservoir. Must exceed Balance Point. Original growth and existing reserve are unaffected; configured exceptional fills bypass this curve.");
                float speed = settings.GrowthPerSecond * 100f;
                if (ImGui.DragFloat("Initial Digestion Rate", ref speed, 0.1f, 0f, 10000f, "%.1f%% /s"))
                { settings.GrowthPerSecond = speed / 100f; configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Starting depletion rate for a new reserve cycle, not a minimum. Pulses can reduce it to zero; a quiet period lets it rise again. Changes apply when a new reserve starts. Emptying or disabling resets the cycle.");
                float delay = settings.DigestionNoPulseDelaySeconds;
                if (ImGui.InputFloat("No-Pulse Delay (s)", ref delay, 0f, 0f, "%.3f"))
                { settings.DigestionNoPulseDelaySeconds = delay; settings.Validate(); configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Wait this long without a growth pulse, then increase digestion once per full second. Delay 3 means the first increase is at 4 seconds. Each pulse restarts the wait, even with zero reduction. Mere deposits and ambient growth do not reset it.");
                float increase = settings.DigestionIncreasePerSecond * 100f;
                if (ImGui.InputFloat("Digestion Increase / Second", ref increase, 0f, 0f, "%.3f"))
                { settings.DigestionIncreasePerSecond = increase / 100f; settings.Validate(); configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Percentage points/s added each second after No-Pulse Delay. Initial 5, increase 2: 5 -> 7 -> 9%/s. Zero disables acceleration. Maximum total rate is 10000%/s.");
                float reduction = settings.DigestionDecreasePerPulse * 100f;
                if (ImGui.InputFloat("Digestion Reduction / Pulse", ref reduction, 0f, 0f, "%.3f"))
                { settings.DigestionDecreasePerPulse = reduction / 100f; settings.Validate(); configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Percentage points/s removed per released growth pulse, down to zero. Initial 50 and reduction 50 stops depletion after one pulse. At zero the reserve still drives ambient growth. Each pulse restarts No-Pulse Delay; heartbeats and ambient growth do not count.");
                if (id is "self" or "players")
                {
                    bool boneEnabled = settings.BoneEnabled;
                    if (ImGui.Checkbox("Reserve Bone", ref boneEnabled))
                    { settings.BoneEnabled = boneEnabled; configuration.Save(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Customize+ required. Added Players use intercepted profiles. Independent of heartbeat enable.");
                    if (boneEnabled)
                    {
                        string boneName = settings.BoneName;
                        if (ImGui.InputText("Bone Name", ref boneName, 128))
                        { settings.BoneName = boneName; configuration.Save(); }
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Exact JP bone name. n_root is reserved.");
                        float addition = settings.BoneMaximumAddition;
                        if (ImGui.DragFloat("Maximum Bone Addition", ref addition, 0.005f, 0f, 5f, "%.3f"))
                        { settings.BoneMaximumAddition = addition; configuration.Save(); }
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Extra bone scale at a full reserve; half at half-full, zero when empty. Added on top of the base profile, size-driven growth and heartbeat pulse.");
                    }
                }
            }
        }
        ImGui.PopID();
    }

    private void DrawSizeDrain(SizeDrainSettings settings, string id)
    {
        if (!ImGui.CollapsingHeader($"Size Drain##{id}")) return;
        ImGui.PushID($"SizeDrain{id}");
        bool enabled = settings.Enabled;
        if (ImGui.Checkbox("Size Drain", ref enabled))
        { settings.Enabled = enabled; configuration.SaveSizeDrain(settings); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Nearby sources grant growth once per second, even outside combat and beyond the size limit. Sources do not shrink.");
        if (enabled)
        {
            bool inDuties = settings.EnableInDuties;
            if (ImGui.Checkbox("Enable in Duties", ref inDuties))
            { settings.EnableInDuties = inDuties; configuration.SaveSizeDrain(settings); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Off: Size Drain only outside duties; entering clears contributor timers. Aetherytes, stored digestion and already accumulated growth are unaffected.");
            if (ImGui.TreeNode("Normal Settings"))
            {
                DrawSizeDrainMode(settings, id + "Normal");
                ImGui.TreePop();
            }
            if (inDuties && ImGui.TreeNode("Duty Overrides"))
            {
                bool useOverrides = settings.UseDutyOverrides;
                if (ImGui.Checkbox("Use Duty Overrides", ref useOverrides))
                {
                    settings.UseDutyOverrides = useOverrides;
                    if (useOverrides && settings.DutyOverrides == null)
                    {
                        settings.DutyOverrides = SizeDrainSettings.CopyOf(settings);
                        settings.DutyOverrides.UseDutyOverrides = false;
                    }
                    configuration.SaveSizeDrain(settings);
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Separate duty settings. First enable copies normal settings; disabling uses normal settings in duties.");
                if (useOverrides && settings.DutyOverrides != null)
                    DrawSizeDrainMode(settings.DutyOverrides, id + "Duty");
                ImGui.TreePop();
            }
        }
        ImGui.PopID();
    }

    private void DrawSizeDrainMode(SizeDrainSettings settings, string id)
    {
        ImGui.PushID(id);
        bool ignoreLimit = settings.IgnoreSizeLimit;
        if (ImGui.Checkbox("Ignore Size Limit", ref ignoreLimit))
        { settings.IgnoreSizeLimit = ignoreLimit; configuration.SaveSizeDrain(settings); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Size drain's direct growth and anticipation/tail growth can exceed Size Limit. Reserve output and chain/exceptional bonuses have separate rules. Applies to this normal/duty mode.");
        bool everyone = settings.Everyone;
        if (ImGui.Checkbox("Everyone Near Me", ref everyone))
        { settings.Everyone = everyone; configuration.SaveSizeDrain(settings); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("All loaded, living players and NPCs in range of each receiving character, excluding itself. Includes companions and retainers. Overrides the name list while enabled.");
        if (!everyone)
        {
            string input = drainNameInputs.TryGetValue(id, out var saved) ? saved : string.Empty;
            if (ImGui.InputText("Monster / NPC Name", ref input, 128)) drainNameInputs[id] = input;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Part of an NPC name, ignoring case. Behemoth matches any name containing behemoth.");
            ImGui.SameLine();
            if (ImGui.Button("Add") && !string.IsNullOrWhiteSpace(input))
            {
                string name = input.Trim();
                if (!settings.Names.Exists(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))) settings.Names.Add(name);
                drainNameInputs[id] = string.Empty;
                configuration.SaveSizeDrain(settings);
            }
            for (int i = 0; i < settings.Names.Count; i++)
            {
                ImGui.PushID(i);
                if (ImGui.SmallButton("Remove"))
                { settings.Names.RemoveAt(i--); configuration.SaveSizeDrain(settings); ImGui.PopID(); continue; }
                ImGui.SameLine();
                ImGui.TextUnformatted(settings.Names[i]);
                ImGui.PopID();
            }
        }
        int maximumTargets = settings.MaximumTargets;
        if (ImGui.SliderInt("Maximum Targets", ref maximumTargets, 1, 64))
        { settings.MaximumTargets = maximumTargets; configuration.SaveSizeDrain(settings); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Per receiving character. Keeps active targets until expiry or range exit; limits both growth sources and their effects.");
        if (ImGui.TreeNode("Random Contributors"))
        {
            bool randomContributors = settings.RandomContributors;
            if (ImGui.Checkbox("Random Contributors", ref randomContributors))
            { settings.RandomContributors = randomContributors; configuration.SaveSizeDrain(settings); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Each nearby source rolls independently for a temporary contribution. Works with Everyone or the name list.");
            if (randomContributors)
            {
                float chance = settings.ContributorChancePercent;
                if (ImGui.SliderFloat("Chance per Check", ref chance, 0f, 100f, "%.1f%%"))
                { settings.ContributorChancePercent = chance; configuration.SaveSizeDrain(settings); }
                float retry = settings.ContributorRetrySeconds;
                if (ImGui.DragFloat("Retry Delay (s)", ref retry, 0.1f, 0.1f, 300f, "%.1f"))
                { settings.ContributorRetrySeconds = retry; configuration.SaveSizeDrain(settings); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Wait after a failed roll or an expired contribution. One roll on entering range; no rolls while active.");
                float minimum = settings.ContributorMinimumSeconds;
                if (ImGui.DragFloat("Minimum Duration (s)", ref minimum, 0.1f, 0.1f, 300f, "%.1f"))
                { settings.ContributorMinimumSeconds = minimum; configuration.SaveSizeDrain(settings); }
                float maximum = settings.ContributorMaximumSeconds;
                if (ImGui.DragFloat("Maximum Duration (s)", ref maximum, 0.1f, settings.ContributorMinimumSeconds, 300f, "%.1f"))
                { settings.ContributorMaximumSeconds = maximum; configuration.SaveSizeDrain(settings); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Duration is chosen on activation. Leaving range ends contribution unless lingering is enabled. Multiple sources can overlap.");
            }
            ImGui.TreePop();
        }
        float range = settings.Range;
        if (ImGui.DragFloat("Range", ref range, 0.1f, 0.1f, 100f, "%.1f"))
        { settings.Range = Math.Clamp(range, 0.1f, 100f); configuration.SaveSizeDrain(settings); }
        bool sizeRange = settings.SizeDrivenRange;
        if (ImGui.Checkbox("Range Grows With Size", ref sizeRange))
        { settings.SizeDrivenRange = sizeRange; configuration.SaveSizeDrain(settings); }
        if (sizeRange)
        {
            float gain = settings.RangePerScale, maximum = settings.MaximumRange;
            if (ImGui.DragFloat("Range per 1x", ref gain, 0.1f, 0f, 100f, "%.1f"))
            { settings.RangePerScale = gain; configuration.SaveSizeDrain(settings); }
            if (ImGui.DragFloat("Maximum Range", ref maximum, 0.1f, settings.Range, 100f, "%.1f"))
            { settings.MaximumRange = maximum; configuration.SaveSizeDrain(settings); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Based on settled size, excluding overshoot. Limited to loaded entities.");
        }
        if (ImGui.TreeNode("Exposure & Lingering"))
        {
            bool exposure = settings.ExposureBuildup;
            if (ImGui.Checkbox("Exposure Buildup", ref exposure))
            { settings.ExposureBuildup = exposure; configuration.SaveSizeDrain(settings); }
            if (exposure)
            {
                float seconds = settings.ExposureSeconds;
                if (ImGui.DragFloat("Exposure Time (s)", ref seconds, 0.1f, 0.1f, 300f, "%.1f"))
                { settings.ExposureSeconds = seconds; configuration.SaveSizeDrain(settings); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Time at the source before contribution can begin. Up to 4x longer at range edge. Random rolls start after exposure. Leaving range resets buildup.");
            }
            bool linger = settings.LingeringCorruption;
            if (ImGui.Checkbox("Lingering Corruption", ref linger))
            { settings.LingeringCorruption = linger; configuration.SaveSizeDrain(settings); }
            if (linger)
            {
                float seconds = settings.LingerSeconds;
                if (ImGui.DragFloat("Linger Time (s)", ref seconds, 0.1f, 0.1f, 300f, "%.1f"))
                { settings.LingerSeconds = seconds; configuration.SaveSizeDrain(settings); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Contribution fades after leaving range. Ends on expiry, death or despawn. Still occupies a target slot.");
            }
            ImGui.TreePop();
        }
        float peak = settings.PeakHitPercent;
        if (ImGui.DragFloat("Peak Hit", ref peak, 0.01f, 0f, 100f, "%.2f%% HP"))
        { settings.PeakHitPercent = Math.Clamp(peak, 0f, 100f); configuration.SaveSizeDrain(settings); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Per-source maximum at zero distance, falling smoothly to zero at range. Sources stack. Uses the profile's damage multiplier, HP allowance and accumulator delay.");
        if (ImGui.TreeNode("Drain VFX"))
        {
            // Keep these controls in a stable layout before and after enabling.
            string receiverPath = settings.ReceiverVfxPath ?? string.Empty;
            if (ImGui.InputText("Receiver AVFX", ref receiverPath, 512))
            { settings.ReceiverVfxPath = receiverPath; configuration.SaveSizeDrain(settings); }
            bool receiver = settings.ReceiverVfxEnabled;
            bool receiverMissing = string.IsNullOrWhiteSpace(receiverPath);
            ImGui.BeginDisabled(receiverMissing && !receiver);
            if (ImGui.Checkbox("Receiver VFX", ref receiver))
            { settings.ReceiverVfxEnabled = receiver; configuration.SaveSizeDrain(settings); }
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(receiverMissing ? "Enter an AVFX path first." : "Looping effect on the growing character.");

            string sourcePath = settings.SourceVfxPath ?? string.Empty;
            if (ImGui.InputText("Target AVFX", ref sourcePath, 512))
            { settings.SourceVfxPath = sourcePath; configuration.SaveSizeDrain(settings); }
            bool source = settings.SourceVfxEnabled;
            bool sourceMissing = string.IsNullOrWhiteSpace(sourcePath);
            ImGui.BeginDisabled(sourceMissing && !source);
            if (ImGui.Checkbox("Target VFX", ref source))
            { settings.SourceVfxEnabled = source; configuration.SaveSizeDrain(settings); }
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(sourceMissing ? "Enter an AVFX path first." : "Effect on each contributing source. Shared sources use Self's settings first.");

            ImGui.TreePop();
        }
        ImGui.PopID();
    }

    private bool DrawCustomizeProfileChoice(string label, Guid current, string emptyLabel, out Guid selected)
    {
        selected = current;
        string preview = current == Guid.Empty ? emptyLabel : current.ToString();
        foreach (var profile in plugin.BoneHeartbeat.Profiles)
            if (profile.Id == current) preview = profile.Name;
        bool changed = false;
        if (ImGui.BeginCombo(label, preview))
        {
            if (ImGui.Selectable(emptyLabel, current == Guid.Empty)) { selected = Guid.Empty; changed = true; }
            foreach (var profile in plugin.BoneHeartbeat.Profiles)
                if (ImGui.Selectable($"{profile.Name}##{profile.Id}", current == profile.Id))
                { selected = profile.Id; changed = true; }
            ImGui.EndCombo();
        }
        return changed;
    }

    private void DrawProfileBlend(BoneHeartbeatSettings settings, bool addedPlayers)
    {
        if (!ImGui.TreeNode("Size-driven profile blend")) return;
        var blend = settings.Blend;
        bool changed = false, enabled = blend.Enabled;
        if (ImGui.Checkbox("Enable blend", ref enabled)) { blend.Enabled = enabled; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Blend the base toward the target using settled size, excluding growth overshoot. Bone growth, reserve, heartbeat, jaw and height are applied on top. Independent of Enable Bone Heartbeat.");
        if (addedPlayers)
        {
            if (DrawCustomizeProfileChoice("Base Profile", settings.BaseProfileId, "Intercepted profile (Auto)", out var source))
            { settings.BaseProfileId = source; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Auto uses each player's incoming synced profile. An explicit choice uses that local profile while blending is enabled. Interception must be enabled for the player.");
        }
        if (DrawCustomizeProfileChoice("Target Profile", blend.TargetProfileId, "Choose target", out var target))
        { blend.TargetProfileId = target; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Use compatible skeletons. Child scale blends continuously. If inheritance flags differ, affected position/rotation components ease through neutral while the body keeps blending.");
        if (ImGui.SmallButton("Refresh choices")) plugin.BoneHeartbeat.RefreshProfiles();
        ImGui.SameLine();
        if (ImGui.SmallButton("Retry blend"))
        { if (addedPlayers) plugin.PlayerEffects.RetryBlend(); else plugin.BoneHeartbeat.Retry(); }
        float start = blend.StartScale, end = blend.EndScale;
        ImGui.SetNextItemWidth(100f);
        if (ImGui.InputFloat("Base at size", ref start, 0, 0, "%.3f")) { blend.StartScale = start; changed = true; }
        ImGui.SetNextItemWidth(100f);
        if (ImGui.InputFloat("Target at size", ref end, 0, 0, "%.3f")) { blend.EndScale = end; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Size multiplier: 1 is starting size. Beyond this size the blend stays at the target; shrinking reverses the blend.");
        float transition = blend.TransitionSeconds;
        ImGui.SetNextItemWidth(100f);
        if (ImGui.InputFloat("Blend transition time (s)", ref transition, 0, 0, "%.3f"))
        { blend.TransitionSeconds = transition; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Smooths bone shape and profile height offsets after each size change, including shrinking. Roughly 99% complete in this time. Does not delay growth or change pulse timing. Range 0.05–10 seconds.");
        float baseHeight = blend.BaseHeightOffset, targetHeight = blend.TargetHeightOffset;
        ImGui.SetNextItemWidth(100f);
        if (ImGui.InputFloat("Base profile height offset", ref baseHeight, 0, 0, "%.3f"))
        { blend.BaseHeightOffset = baseHeight; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Extra root Y at the base profile. Blends toward the target offset as size increases. Negative lowers. Existing profile root position and flat/growth/pose offsets remain additive.");
        ImGui.SetNextItemWidth(100f);
        if (ImGui.InputFloat("Target profile height offset", ref targetHeight, 0, 0, "%.3f"))
        { blend.TargetHeightOffset = targetHeight; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Extra root Y at the target profile. Uses the same blend progress as the bones, reverses while shrinking, and is capped at this value above Target at size.");
        if (changed) { blend.Validate(); configuration.Save(); }
        if (enabled) ImGui.TextWrapped(addedPlayers ? plugin.PlayerEffects.BlendStatus : plugin.BoneHeartbeat.BlendStatus);
        ImGui.TreePop();
    }

    private void DrawChatGrowth(ChatGrowthSettings settings, string id)
    {
        if (!ImGui.CollapsingHeader($"Chat triggers##{id}")) return;
        ImGui.PushID("chat-growth-" + id);
        bool changed = false, enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled", ref enabled)) { settings.Enabled = enabled; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Incoming chat can grow each living character selected by this profile. Requires delta growth. All matching words and repeated occurrences stack into one immediate pulse per message; pending damage stays queued.");
        int speaker = (int)settings.Speaker;
        if (ImGui.Combo("Speaker", ref speaker, "Anyone\0Yourself\0Others\0"))
        { settings.Speaker = (GrowthChatSpeaker)speaker; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Yourself means the local player running Delta Suite, across all profile tabs. Others excludes that player. Unknown senders only match Anyone.");
        if (ImGui.TreeNode("Channels"))
        {
            foreach (var channel in Enum.GetValues<GrowthChatChannels>())
            {
                if (channel is GrowthChatChannels.None or GrowthChatChannels.All) continue;
                bool use = (settings.Channels & channel) != 0;
                string label = channel switch { GrowthChatChannels.FreeCompany => "Free Company", GrowthChatChannels.CrossLinkshell => "Cross-world linkshells", GrowthChatChannels.Linkshell => "Linkshells", GrowthChatChannels.Emote => "Custom /em text", _ => channel.ToString() };
                if (ImGui.Checkbox(label, ref use))
                { settings.Channels = use ? settings.Channels | channel : settings.Channels & ~channel; changed = true; }
            }
            ImGui.TreePop();
        }
        bool whole = settings.WholeWords, bypass = settings.BypassSizeLimit;
        if (ImGui.Checkbox("Whole words", ref whole)) { settings.WholeWords = whole; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Case is ignored. Whole words matches grow in 'grow bigger', but not in 'growing'. Phrases are literal. Each row and each occurrence stacks.");
        ImGui.SameLine();
        if (ImGui.Checkbox("Bypass size limit", ref bypass)) { settings.BypassSizeLimit = bypass; changed = true; }
        float cooldown = settings.CooldownSeconds;
        ImGui.SetNextItemWidth(100f);
        if (ImGui.InputFloat("Cooldown (s)", ref cooldown, 0, 0, "%.2f")) { settings.CooldownSeconds = cooldown; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Shared across speakers for this profile. 0 accepts every matching message. Messages during cooldown are discarded.");
        if (ImGui.BeginTable("words", 3, ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Word / phrase", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Growth", ImGuiTableColumnFlags.WidthFixed, 85f);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 30f);
            ImGui.TableHeadersRow();
            for (int i = 0; i < settings.Rules.Count; i++)
            {
                var rule = settings.Rules[i];
                ImGui.PushID(i); ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.SetNextItemWidth(-1);
                string text = rule.Text;
                if (ImGui.InputText("##word", ref text, 128)) { rule.Text = text; changed = true; }
                ImGui.TableNextColumn(); ImGui.SetNextItemWidth(-1);
                float amount = rule.Growth;
                if (ImGui.InputFloat("##growth", ref amount, 0, 0, "%.3f")) { rule.Growth = amount; changed = true; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Extra size per occurrence. 0.05 adds +0.05x.");
                ImGui.TableNextColumn(); bool remove = ImGui.SmallButton("X"); ImGui.PopID();
                if (remove) { settings.Rules.RemoveAt(i--); changed = true; }
            }
            ImGui.EndTable();
        }
        ImGui.BeginDisabled(settings.Rules.Count >= 128);
        if (ImGui.Button("+")) { settings.Rules.Add(new()); changed = true; }
        ImGui.EndDisabled();
        if (changed) { settings.Validate(); configuration.Save(); }
        if (enabled) ImGui.TextWrapped(plugin.ChatGrowthStatus);
        ImGui.PopID();
    }

    private void DrawEmoteGrowth(EmoteGrowthSettings settings, string id)
    {
        if (!ImGui.CollapsingHeader($"Emotes##{id}")) return;
        ImGui.PushID("emote-growth-" + id);
        bool changed = false, enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled", ref enabled)) { settings.Enabled = enabled; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Enable emote growth, pose height and playback speed. Growth uses this profile's limit and effects; height and speed can be used with Growth set to zero.");
        for (int i = 0; i < settings.Rules.Count; i++)
        {
            var rule = settings.Rules[i];
            ImGui.PushID(i);
            string label = rule.EmoteId == 0 ? "Choose emote" :
                Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>().GetRowOrDefault(rule.EmoteId)?.Name.ExtractText() ?? $"Emote {rule.EmoteId}";
            ImGui.SetNextItemWidth(Math.Max(180f, ImGui.GetContentRegionAvail().X - 40f));
            if (ImGui.BeginCombo("##emote", label))
            {
                if (ImGui.IsWindowAppearing()) { emoteSearch = string.Empty; ImGui.SetKeyboardFocusHere(); }
                ImGui.InputTextWithHint("##search", "Search emotes", ref emoteSearch, 100);
                if (emoteChoices.Count == 0)
                    foreach (var entry in Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>())
                    {
                        string name = entry.Name.ExtractText();
                        if (entry.RowId != 0 && !string.IsNullOrWhiteSpace(name)) emoteChoices.Add((entry.RowId, name));
                    }
                foreach (var choice in emoteChoices)
                {
                    if (!choice.Name.Contains(emoteSearch, StringComparison.OrdinalIgnoreCase)) continue;
                    if (ImGui.Selectable($"{choice.Name}##{choice.Id}", rule.EmoteId == choice.Id))
                    { rule.EmoteId = choice.Id; changed = true; }
                }
                ImGui.EndCombo();
            }
            ImGui.SameLine(); bool remove = ImGui.SmallButton("X");
            int trigger = (int)rule.Trigger;
            ImGui.SetNextItemWidth(110f);
            if (ImGui.Combo("##trigger", ref trigger, "Used\0Received\0"))
            { rule.Trigger = (EmoteGrowthTrigger)trigger; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Used: this character performs it. Received: someone directs it at this character. Multiple performers contribute independently; first matching row per direction wins.");
            ImGui.SameLine(); float amount = rule.Growth;
            ImGui.SetNextItemWidth(85f);
            if (ImGui.InputFloat("Growth", ref amount, 0, 0, "%.3f")) { rule.Growth = amount; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Extra size per tick. 0.1 adds +0.1x; 0 disables growth only.");
            ImGui.SameLine(); float interval = rule.IntervalSeconds;
            ImGui.SetNextItemWidth(85f);
            if (ImGui.InputFloat("Every (s)", ref interval, 0, 0, "%.2f")) { rule.IntervalSeconds = interval; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("0 = once per use. Received emote notifications each count, including repeated uses of the same emote. Positive values also repeat while its animation stays active; natural loop cycles are not new uses.");
            bool bypassLimit = rule.BypassSizeLimit;
            if (ImGui.Checkbox("Bypass size limit", ref bypassLimit)) { rule.BypassSizeLimit = bypassLimit; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("This emote's growth can exceed the profile's settled size limit. Other growth keeps its normal allowance. Normal shrinking still applies.");
            bool heightEnabled = rule.EnableHeightOffset;
            if (ImGui.Checkbox("Height offset", ref heightEnabled)) { rule.EnableHeightOffset = heightEnabled; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Replaces this character's flat height while they perform this emote. Takes priority over sitting height. Growth height remains unchanged. First row for the emote wins, regardless of Used/Received.");
            ImGui.SameLine();
            ImGui.BeginDisabled(!heightEnabled);
            float height = rule.HeightOffset;
            ImGui.SetNextItemWidth(85f);
            if (ImGui.InputFloat("##height", ref height, 0, 0, "%.3f")) { rule.HeightOffset = height; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Flat root Y offset. Negative lowers; zero is a valid replacement. Not multiplied by size.");
            ImGui.EndDisabled();
            ImGui.SameLine();
            float speed = rule.PlaySpeed;
            ImGui.SetNextItemWidth(85f);
            if (ImGui.InputFloat("Play speed", ref speed, 0, 0, "%.3f")) { rule.PlaySpeed = speed; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Local playback of this character's own emote. 1 = unchanged; 0.5 = half speed. Range 0.1–2. Affects matching emote animation slots, not growth tick timing. First row wins.");
            ImGui.Separator(); ImGui.PopID();
            if (remove) { settings.Rules.RemoveAt(i--); changed = true; }
        }
        ImGui.BeginDisabled(settings.Rules.Count >= 128);
        if (ImGui.Button("+")) { settings.Rules.Add(new()); changed = true; }
        ImGui.EndDisabled();
        if (changed) { settings.Validate(); configuration.Save(); }
        if (settings.Enabled)
        {
            ImGui.TextUnformatted(plugin.EmoteGrowthStatus);
            if (ImGui.IsItemHovered() && plugin.LastGrowthEmote.Length > 0) ImGui.SetTooltip(plugin.LastGrowthEmote);
            if (settings.Rules.Exists(r => r.PlaySpeed != 1f))
            {
                ImGui.TextUnformatted(plugin.EmoteSpeedStatus);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(plugin.EmoteSpeedDetails);
            }
            if (settings.Rules.Exists(r => r.Trigger == EmoteGrowthTrigger.Received && r.Growth > 0f))
            {
                ImGui.TextUnformatted(plugin.ReceivedEmoteStatus);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(plugin.ReceivedEmoteDetails);
            }
            if (ImGui.SmallButton("Retry")) plugin.RetryEmoteGrowth();
        }
        ImGui.PopID();
    }

    private void DrawActionGrowth(ActionGrowthSettings settings, string id)
    {
        if (!ImGui.CollapsingHeader($"Skills & Actions##{id}")) return;
        ImGui.PushID("action-growth-" + id);
        bool enabled = settings.Enabled;
        if (ImGui.Checkbox("Enabled", ref enabled)) { settings.Enabled = enabled; configuration.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Choose receiving an effect, successfully using a skill, or periodic damage/healing ticks. Growth is immediate. Existing pulse, limits and feedback apply. Does not release pending damage.");
        bool changed = false;
        for (int i = 0; i < settings.Rules.Count; i++)
        {
            var rule = settings.Rules[i];
            ImGui.PushID(i);
            ImGui.SetNextItemWidth(Math.Max(140f, ImGui.GetContentRegionAvail().X - 150f));
            bool overTime = rule.Trigger == ActionGrowthTrigger.OverTime;
            string name = overTime ? "Any damage / healing tick" : rule.Name;
            if (ImGui.InputTextWithHint("##skill", "Skill name", ref name, 128, overTime ? ImGuiInputTextFlags.ReadOnly : ImGuiInputTextFlags.None) && !overTime)
            { rule.Name = name; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(overTime
                ? "Any periodic effect received by this profile. One contribution per reported tick; combined effects count once. First Over time row wins. Skill name is not used."
                : "Exact skill name in your game language. Case ignored. Identical names match all action IDs with that name; the first matching row is used.");
            ImGui.SameLine(); ImGui.SetNextItemWidth(90f);
            float growth = rule.Growth;
            if (ImGui.InputFloat("##growth", ref growth, 0, 0, "%.3f"))
            { rule.Growth = float.IsFinite(growth) ? Math.Clamp(growth, 0, ImmediateGrowth.Maximum) : 0; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Extra base-size multiplier per trigger. Over time adds this for each reported damage or healing tick. 0.1 adds +0.1x. 0 disables this row.");
            ImGui.SetNextItemWidth(170f);
            int trigger = (int)rule.Trigger;
            if (ImGui.Combo("Trigger", ref trigger, "Receiving effect\0Successful use\0Over time\0"))
            { rule.Trigger = (ActionGrowthTrigger)trigger; changed = true; }
            ImGui.SameLine(); bool remove = ImGui.SmallButton("X");
            ImGui.PopID();
            if (remove) { settings.Rules.RemoveAt(i--); changed = true; }
        }
        ImGui.BeginDisabled(settings.Rules.Count >= 128);
        if (ImGui.Button("+")) { settings.Rules.Add(new()); changed = true; }
        ImGui.EndDisabled();
        if (changed) configuration.Save();
        if (enabled)
        {
            ImGui.TextUnformatted(plugin.ActionObserver.Status);
            if (ImGui.IsItemHovered() && plugin.ActionObserver.LastAction.Length > 0)
                ImGui.SetTooltip("Last received: " + plugin.ActionObserver.LastAction);
            if (settings.Rules.Exists(r => r.Trigger == ActionGrowthTrigger.OverTime))
            {
                ImGui.TextUnformatted(plugin.PeriodicObserver.Status);
                if (ImGui.IsItemHovered() && plugin.PeriodicObserver.LastTick.Length > 0)
                    ImGui.SetTooltip("Last received: " + plugin.PeriodicObserver.LastTick);
            }
            if (ImGui.Button("Retry##action-observer")) { plugin.ActionObserver.Retry(); plugin.PeriodicObserver.Retry(); }
        }
        if (id == "self")
        {
            ImGui.TextDisabled("/deltapulse 0.1");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Immediately add Self growth from a command or macro. Add <t> to pulse your current target using its matching profile. The skills toggle is not required.");
        }
        ImGui.PopID();
    }

    private bool DrawBonusSound(string label, PulseSoundSettings settings, SCActorGroup group, PulseSoundKind kind)
    {
        ImGui.PushID(label + "-sound");
        bool changed = false;
        bool sound = settings.Enabled;
        if (ImGui.Checkbox(label + " Sound", ref sound)) { settings.Enabled = sound; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(kind == PulseSoundKind.Chain
            ? "Starts on the first chain link. Overlapping chains share one sound per actor; later links do not restart it."
            : "Plays on each exceptional pulse, including successful chain rolls. Independent of normal growth sound and its cooldown.");
        if (sound && ImGui.TreeNode(label + " SCD"))
        {
            string path = settings.Path;
            if (ImGui.InputText("SCD Path", ref path, 512)) { settings.Path = path; changed = true; }
            int index = settings.Index;
            if (ImGui.InputInt("Sound Index", ref index)) { settings.Index = index; changed = true; }
            float volume = settings.Volume;
            if (ImGui.InputFloat("Volume (x)", ref volume, 0, 0, "%.2f")) { settings.Volume = volume; changed = true; }
            bool sizeVolume = settings.SizeVolume;
            if (ImGui.Checkbox("Louder With Size", ref sizeVolume)) { settings.SizeVolume = sizeVolume; changed = true; }
            if (sizeVolume)
            {
                float gain = settings.VolumeGain, max = settings.MaximumVolume;
                if (ImGui.InputFloat("Volume Gain / 1x", ref gain, 0, 0, "%.3f")) { settings.VolumeGain = gain; changed = true; }
                if (ImGui.InputFloat("Maximum Volume (x)", ref max, 0, 0, "%.2f")) { settings.MaximumVolume = max; changed = true; }
            }
            bool sizeRate = settings.SizeRate;
            if (ImGui.Checkbox("Lower Pitch With Size", ref sizeRate)) { settings.SizeRate = sizeRate; changed = true; }
            if (sizeRate)
            {
                float drop = settings.RateDrop, min = settings.MinimumRate;
                if (ImGui.InputFloat("Rate Drop / 1x", ref drop, 0, 0, "%.3f")) { settings.RateDrop = drop; changed = true; }
                if (ImGui.InputFloat("Minimum Rate", ref min, 0, 0, "%.3f")) { settings.MinimumRate = min; changed = true; }
            }
            if (kind == PulseSoundKind.Chain)
            {
                bool keep = settings.KeepThroughChain;
                if (ImGui.Checkbox("Keep Through Chain", ref keep)) { settings.KeepThroughChain = keep; changed = true; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Keeps sound running through all overlapping chains and their final overshoot, then fades. Off: play once at the start, with no repeats.");
                if (keep)
                {
                    int mode = settings.ChainRepeat ? 1 : 0;
                    if (ImGui.Combo("Playback Mode", ref mode, "Looping SCD\0Replay Every\0")) { settings.ChainRepeat = mode == 1; changed = true; }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Looping SCD uses the file's own loop. Replay Every restarts the sound on an independent timer; it does not stack voices.");
                    if (settings.ChainRepeat)
                    {
                        float interval = settings.ChainRepeatSeconds;
                        if (ImGui.InputFloat("Replay Every (s)", ref interval, 0, 0, "%.3f")) { settings.ChainRepeatSeconds = interval; changed = true; }
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("0.05–300 seconds between starts. Short intervals cut off the previous playback. No new replay starts during fade-out.");
                    }
                }
                float fade = settings.ChainFadeOutSeconds;
                if (ImGui.InputFloat("Fade Out (s)", ref fade, 0, 0, "%.3f")) { settings.ChainFadeOutSeconds = fade; changed = true; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("0.05–30 seconds after the final chain overshoot ends. If overshoot is disabled, starts after the final link. A one-shot that ends earlier finishes naturally.");
            }
            if (ImGui.Button("Test SCD")) plugin.TestPulseSound(group, kind, settings);
            if (kind == PulseSoundKind.Chain && ImGui.IsItemHovered()) ImGui.SetTooltip("Preview a 3-second chain session, then the configured fade.");
            ImGui.SameLine();
            if (ImGui.Button("Stop SCD")) plugin.StopPulseSound(group, kind);
            ImGui.TextWrapped(plugin.PulseSoundStatus(group, kind));
            ImGui.TreePop();
        }
        ImGui.PopID();
        return changed;
    }

    private bool DrawBonusVfxLayers(string id, List<BonusVfxLayer> layers)
    {
        ImGui.PushID(id);
        bool changed = false;
        for (int i = 0; i < layers.Count; i++)
        {
            ImGui.PushID(i);
            var layer = layers[i];
            if (ImGui.TreeNode($"Layer {i + 1}"))
            {
                string path = layer.Path;
                if (ImGui.InputText("AVFX", ref path, 512)) { layer.Path = path; changed = true; }
                float duration = layer.DurationSeconds;
                if (ImGui.InputFloat("Duration (s)", ref duration, 0, 0, "%.2f")) { layer.DurationSeconds = duration; changed = true; }
                bool restart = layer.Restart;
                if (ImGui.Checkbox("Restart", ref restart)) { layer.Restart = restart; changed = true; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Restart this layer on another matching pulse. Off lets an active copy finish. Normal growth VFX are not triggered by chain links.");
                bool remove = ImGui.Button("Remove Layer");
                ImGui.TreePop();
                if (remove) { layers.RemoveAt(i--); changed = true; }
            }
            ImGui.PopID();
        }
        if (layers.Count < 16 && ImGui.Button("+ Add VFX Layer"))
        { layers.Add(new BonusVfxLayer()); changed = true; }
        ImGui.PopID();
        return changed;
    }

    private void DrawGrowthBonuses(GrowthBonusSettings settings, DigestionSettings digestion, string id)
    {
        if (!ImGui.CollapsingHeader($"Random Growth Bonuses##{id}")) return;
        ImGui.PushID("growth-bonuses-" + id);
        var group = id == "self" ? SCActorGroup.Self : id == "players" ? SCActorGroup.Player : SCActorGroup.Monster;
        bool changed = false;
        bool chains = settings.ChainsEnabled;
        if (ImGui.Checkbox("Chain Pulses", ref chains)) { settings.ChainsEnabled = chains; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Any released growth pulse can start timed follow-up pulses. Chains run independently alongside normal pulses; continuous reserve and bridge growth do not roll.");
        if (chains)
        {
            bool ignoreLimit = settings.ChainIgnoreSizeLimit ?? false;
            if (ImGui.Checkbox("Ignore Size Limit##chain", ref ignoreLimit))
            { settings.ChainIgnoreSizeLimit = ignoreLimit; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Controls each chain link independently of its starting pulse. Exceptional extra has its own rule. Changes affect future links, not size already earned.");
            if (!settings.ChainIgnoreSizeLimit.HasValue)
            {
                ImGui.TextDisabled("Inherited (legacy)");
                ImGui.SameLine();
                if (ImGui.SmallButton("Respect limit##chain"))
                { settings.ChainIgnoreSizeLimit = false; changed = true; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("This older profile still inherits the starting pulse's source rules. Choose Respect limit or tick Ignore Size Limit to replace inheritance.");
            }
            float chance = settings.ChainChancePercent;
            if (ImGui.InputFloat("Chain Chance (%)", ref chance, 0, 0, "%.1f")) { settings.ChainChancePercent = chance; changed = true; }
            float amount = settings.ChainGrowthPercent;
            if (ImGui.InputFloat("Base Link Growth (%)", ref amount, 0, 0, "%.1f")) { settings.ChainGrowthPercent = amount; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Base percent of the original unboosted pulse, 0–1000. Add Increase per Successive Link for each link number. At 100% base and 10% increase: 110%, 120%, 130%. Chain links use Chain Exceptional Chance. Chain and exceptional limit rules apply.");
            float step = settings.ChainGrowthStepPercent;
            if (ImGui.InputFloat("Increase per Successive Link (%)", ref step, 0, 0, "%.1f")) { settings.ChainGrowthStepPercent = step; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Percentage points of the original pulse added per link, 0–1000. Linear progression, not compounded: root 100, then 110, 120, 130 with base 100 and step 10. Each new chain starts over. Zero keeps equal-sized links.");
            float interval = settings.ChainIntervalSeconds;
            if (ImGui.InputFloat("Chain Interval (s)", ref interval, 0, 0, "%.3f")) { settings.ChainIntervalSeconds = interval; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("0.05–10 seconds between chain links. Independent of accumulator timing. New normal pulses do not reset a running chain; overlaps use your existing overshoot duration. Default 0.35s.");
            int maximum = settings.MaximumExtraPulses;
            if (ImGui.InputInt("Maximum Extra Pulses", ref maximum)) { settings.MaximumExtraPulses = maximum; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Your maximum extra links per root pulse; 0 disables chains. No 16-link cap. Stops at this count even at 100% chance. Each link uses overshoot and chain VFX; sound follows the chain session. no growth emote or TMB is triggered. Links reduce digestion but do not increase or reset the normal accumulator delay.");
            changed |= DrawBonusSound("Chain", settings.ChainSound, group, PulseSoundKind.Chain);
            bool chainVfx = settings.ChainVfxEnabled;
            if (ImGui.Checkbox("Chain VFX", ref chainVfx)) { settings.ChainVfxEnabled = chainVfx; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Additional layers on each follow-up link. Chain links never trigger normal growth effects. An exceptional chain also adds exceptional effects.");
            if (chainVfx) changed |= DrawBonusVfxLayers("chain-vfx", settings.ChainVfxLayers);
        }
        bool exceptional = settings.ExceptionalEnabled;
        if (ImGui.Checkbox("Exceptional Pulses", ref exceptional)) { settings.ExceptionalEnabled = exceptional; changed = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Normal pulses and chain links use separate exceptional chances. Both share the multiplier, reserve bonus and exceptional effects.");
        if (exceptional)
        {
            bool ignoreLimit = settings.ExceptionalIgnoreSizeLimit;
            if (ImGui.Checkbox("Ignore Size Limit##exceptional", ref ignoreLimit))
            { settings.ExceptionalIgnoreSizeLimit = ignoreLimit; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Controls only the extra growth from the exceptional multiplier. The original amount keeps its source/chain rule. Reserve fills follow Digestion Reserve's limit rule.");
            float chance = settings.ExceptionalChancePercent;
            if (ImGui.InputFloat("Exceptional Chance (%)", ref chance, 0, 0, "%.1f")) { settings.ExceptionalChancePercent = chance; changed = true; }
            float chainChance = settings.ChainExceptionalChancePercent;
            if (ImGui.InputFloat("Chain Exceptional Chance (%)", ref chainChance, 0, 0, "%.1f")) { settings.ChainExceptionalChancePercent = chainChance; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Independent 0–100% chance per chain link. Default 0 disables exceptional chains. Uses the same exceptional multiplier, reserve bonus, VFX and SCD; does not compound later links.");
            int exceptionalMaximum = settings.MaximumExceptionalPulsesPerChain;
            if (ImGui.InputInt("Maximum Exceptional Pulses per Chain", ref exceptionalMaximum)) { settings.MaximumExceptionalPulsesPerChain = exceptionalMaximum; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Default 1. Each new chain gets its own allowance; 0 disables exceptional chains. Only successful rolls use it. Captured when the chain starts; the original normal pulse does not count.");
            float multiplier = settings.ExceptionalMultiplier;
            if (ImGui.InputFloat("Growth Multiplier", ref multiplier, 0, 0, "%.2f")) { settings.ExceptionalMultiplier = multiplier; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("1–100x the pulse's growth on a successful roll. The added amount follows Exceptional Ignore Size Limit; the original pulse follows its source rules. Reserve-fill growth follows the digestion rule.");
            float fills = settings.ExceptionalReserveFills;
            if (ImGui.InputFloat("Reserve Bonus (x full)", ref fills, 0, 0, "%.3f")) { settings.ExceptionalReserveFills = fills; changed = true; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Adds this many full-reserve amounts on each exceptional pulse, including chain links that pass their separate chance. 0 = off; up to 1000. Uses Full Reserve Reference in Digestion Reserve. Adds to existing storage; ignores hit size, Bonus Stored and deposit balancing. Requires digestion enabled. Ambient growth never rolls this bonus again.");
            if (settings.ExceptionalReserveFills > 0)
            {
                if (!digestion.Enabled) ImGui.TextDisabled("Enable Digestion Reserve.");
                else ImGui.TextDisabled($"Adds {GrowthBonusSettings.Finite(settings.ExceptionalReserveFills, 0, 1000, 0) * (double)digestion.MaximumReserve:0.###} reserve / exceptional pulse");
            }
            changed |= DrawBonusSound("Exceptional", settings.ExceptionalSound, group, PulseSoundKind.Exceptional);
            bool vfx = settings.ExceptionalVfxEnabled;
            if (ImGui.Checkbox("Exceptional VFX", ref vfx)) { settings.ExceptionalVfxEnabled = vfx; changed = true; }
            if (vfx) changed |= DrawBonusVfxLayers("exceptional-vfx", settings.VfxLayers);
        }
        if (changed) { settings.Validate(); configuration.Save(); }
        ImGui.PopID();
    }

    private void DrawGrowthSettings(GrowthSettings settings, string id)
    {
        if (ImGui.CollapsingHeader($"Growth Mode & Base Size##{id}", ImGuiTreeNodeFlags.DefaultOpen))
        {
            bool onlyActiveInCombat = settings.OnlyActiveInCombat;
            if (ImGui.Checkbox($"Only Active in Combat##{id}", ref onlyActiveInCombat))
            {
                settings.OnlyActiveInCombat = onlyActiveInCombat;
                configuration.Save();
            }

            bool growFromDamage = settings.GrowFromDamage;
            if (ImGui.Checkbox($"Grow From Damage##{id}", ref growFromDamage))
            {
                settings.GrowFromDamage = growFromDamage;
                if (growFromDamage)
                {
                    settings.GrowthFromDelta = false;
                }

                configuration.Save();
            }

            bool growthFromDelta = settings.GrowthFromDelta;
            if (ImGui.Checkbox($"Growth From Delta##{id}", ref growthFromDelta))
            {
                settings.GrowthFromDelta = growthFromDelta;
                if (growthFromDelta)
                {
                    settings.GrowFromDamage = false;
                }

                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Macro: /deltapulse enable profile {(id == "players" ? "others" : id)} (or disable).");

            float speed = settings.Speed;
            if (ImGui.DragFloat($"Speed##{id}", ref speed, 0.1f, 0.1f, 100.0f))
            {
                settings.Speed = Math.Clamp(speed, 0.1f, 100f);
                configuration.Save();
            }

            float minScaleMultiplier = settings.MinScaleMultiplier;
            if (ImGui.DragFloat(
                    $"Minimum Size##{id}",
                    ref minScaleMultiplier,
                    0.01f,
                    0.01f,
                    1.00f))
            {
                settings.MinScaleMultiplier = Math.Clamp(minScaleMultiplier, 0.01f, 1f);
                configuration.Save();
            }

            if (settings.GrowFromDamage)
            {
                float maxScaleMultiplier = settings.MaxScaleMultiplier;
                if (ImGui.DragFloat(
                        $"Maximum Size##{id}",
                        ref maxScaleMultiplier,
                        0.1f,
                        1.00f,
                        10.00f))
                {
                    settings.MaxScaleMultiplier = Math.Max(1f, maxScaleMultiplier);
                    configuration.Save();
                }
            }

        }

        if (!settings.GrowthFromDelta) return;
        DrawActionGrowth(settings.ActionGrowth, id);
        DrawEmoteGrowth(settings.EmoteGrowth, id);
        DrawChatGrowth(settings.ChatGrowth, id);
        DrawGrowthBonuses(settings.GrowthBonuses, settings.Digestion, id);

        ImGui.PushID("accumulation-" + id);
        DrawAccumulatingEffects(settings.AccumulatingEffects);
        ImGui.PopID();
        DrawDigestion(settings.Digestion, id);
        DrawSizeDrain(settings.SizeDrain, id);

        if (ImGui.CollapsingHeader($"Aetherytes##{id}"))
        {
            bool aetherGrowth = settings.AetherProximityGrowth;
            if (ImGui.Checkbox($"Aetheryte Proximity Growth##{id}", ref aetherGrowth))
            { settings.AetherProximityGrowth = aetherGrowth; configuration.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Each crystal supplies damage at Hit Interval. Damage rises smoothly as you approach. Overlaps stack; crystal growth follows its Ignore Size Limit option and works outside combat.");
            if (settings.AetherProximityGrowth)
            {
                bool ignoreLimit = settings.AetherIgnoreSizeLimit;
                if (ImGui.Checkbox($"Ignore Size Limit##aether-{id}", ref ignoreLimit))
                { settings.AetherIgnoreSizeLimit = ignoreLimit; configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Crystal growth and its anticipation/tail growth can exceed Size Limit. Digestion, chains and exceptional extra use their own rules. Works outside combat.");
                float hitInterval = settings.AetherHitIntervalSeconds;
                if (ImGui.InputFloat($"Hit Interval (s)##{id}", ref hitInterval, 0, 0, "%.3f"))
                { settings.AetherHitIntervalSeconds = GrowthBonusSettings.Finite(hitInterval, .05f, 60, 1); configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("0.05–60 seconds between crystal hits; default 1. Independent of accumulator delay. Damage is per hit, so shorter intervals increase growth per second. First hit is immediate; no catch-up bursts after a stall. Size drain keeps its own one-second clock.");
                float range = settings.AetherProximityRange;
                if (ImGui.DragFloat($"Aetheryte Range##{id}", ref range, 0.1f, 0.1f, 100f, "%.1f"))
                { settings.AetherProximityRange = Math.Clamp(range, 0.1f, 100f); configuration.Save(); }

                float shardHit = settings.AetherShardHitPercent;
                if (ImGui.DragFloat($"Shard Peak Hit##{id}", ref shardHit, 0.01f, 0f, 100f, "%.2f%% HP"))
                { settings.AetherShardHitPercent = Math.Clamp(shardHit, 0f, 100f); configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Maximum at the source; fades to zero at range. Includes housing crystals. Per-hit HP allowance still applies.");
                float largeHit = settings.AetherLargeHitPercent;
                if (ImGui.DragFloat($"Large Peak Hit##{id}", ref largeHit, 0.01f, 0f, 100f, "%.2f%% HP"))
                { settings.AetherLargeHitPercent = Math.Clamp(largeHit, 0f, 100f); configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Peak HP-equivalent damage from a full-size aetheryte. Per-hit HP allowance still applies.");

                ImGui.PushID($"AetherAudio{id}");
                bool actorSound = settings.AetherActorSound.Enabled;
                if (ImGui.Checkbox("Proximity Sound", ref actorSound))
                { settings.AetherActorSound.Enabled = actorSound; configuration.Save(); }
                if (actorSound) DrawHeartbeatSoundSlot("Proximity Loop", settings.AetherActorSound.Sound);
                bool sourceSound = settings.AetherSourceSound.Enabled;
                if (ImGui.Checkbox("Crystal Sound", ref sourceSound))
                { settings.AetherSourceSound.Enabled = sourceSound; configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("One positional loop at each contributing crystal. Shared crystals use Self's settings first.");
                if (sourceSound) DrawHeartbeatSoundSlot("Crystal Loop", settings.AetherSourceSound.Sound);
                ImGui.PopID();

                bool actorVfx = settings.AetherActorVfxEnabled;
                if (ImGui.Checkbox($"Proximity VFX##{id}", ref actorVfx))
                { settings.AetherActorVfxEnabled = actorVfx; configuration.Save(); }
                if (actorVfx)
                {
                    string path = settings.AetherActorVfxPath;
                    if (ImGui.InputText($"Proximity AVFX##{id}", ref path, 512))
                    { settings.AetherActorVfxPath = path; configuration.Save(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Character effect while affected. Use a looping game .avfx path. Separate from growth VFX.");
                }
                bool sourceVfx = settings.AetherSourceVfxEnabled;
                if (ImGui.Checkbox($"Crystal VFX##{id}", ref sourceVfx))
                { settings.AetherSourceVfxEnabled = sourceVfx; configuration.Save(); }
                if (sourceVfx)
                {
                    string path = settings.AetherSourceVfxPath;
                    if (ImGui.InputText($"Crystal AVFX##{id}", ref path, 512))
                    { settings.AetherSourceVfxPath = path; configuration.Save(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Use a looping .avfx. Shared crystals show one effect; Self takes priority.");
                    bool attached = settings.AetherSourceVfxAttached;
                    if (ImGui.Checkbox($"Attach to Crystal##{id}", ref attached))
                    { settings.AetherSourceVfxAttached = attached; configuration.Save(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Target-bound playback. Disable for world-space AVFX. Character-only bone bindings may not work on crystals.");
                    if (!attached)
                    {
                        float height = settings.AetherSourceVfxHeight;
                        if (ImGui.DragFloat($"Crystal VFX Height##{id}", ref height, 0.1f, -100f, 100f, "%.1f"))
                        { settings.AetherSourceVfxHeight = Math.Clamp(height, -100f, 100f); configuration.Save(); }
                    }
                    ImGui.TextDisabled(plugin.CrystalVfxStatus(settings));
                }
            }

        }

        if (ImGui.CollapsingHeader($"Growth Amount & Accumulator##{id}"))
        {
            float deltaGrowthMultiplier = settings.DeltaGrowthMultiplier;
            if (ImGui.DragFloat(
                    $"Damage Growth Multiplier##{id}",
                    ref deltaGrowthMultiplier,
                    0.1f,
                    0.00f,
                    10.00f))
            {
                settings.DeltaGrowthMultiplier = Math.Max(0f, deltaGrowthMultiplier);
                configuration.Save();
            }

            bool scaleGrowthWithSize = settings.ScaleGrowthWithSize;
            if (ImGui.Checkbox($"Scale Growth With Size##{id}", ref scaleGrowthWithSize))
            {
                settings.ScaleGrowthWithSize = scaleGrowthWithSize;
                configuration.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Compound growth from settled size. Overshoot is excluded.");

            float maximumHealthLossPercent =
                settings.MaximumHealthLossRatioPerTrigger * 100f;
            if (ImGui.DragFloat(
                    $"HP Loss Cap (%)##{id}",
                    ref maximumHealthLossPercent,
                    1.0f,
                    0.00f,
                    100.00f,
                    "%.1f"))
            {
                settings.MaximumHealthLossRatioPerTrigger =
                    Math.Clamp(maximumHealthLossPercent / 100f, 0f, 1f);
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Caps the HP loss counted for each hit.");

            bool damageIgnoreLimit = settings.DamageIgnoreSizeLimit;
            if (ImGui.Checkbox($"Damage: Ignore Size Limit##{id}", ref damageIgnoreLimit))
            { settings.DamageIgnoreSizeLimit = damageIgnoreLimit; configuration.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Real HP loss and Preview Growth can exceed Size Limit, including their anticipation/tail growth. Does not change skills, commands, emote/chat rules or the alternate Grow From Damage mode.");

            bool limitDeltaGrowth = settings.LimitDeltaGrowth;
            if (ImGui.Checkbox($"Limit Delta Growth##{id}", ref limitDeltaGrowth))
            {
                settings.LimitDeltaGrowth = limitDeltaGrowth;
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Caps settled size for sources without Ignore Size Limit. Temporary overshoot can still exceed it. Source rules affect new contributions; turning a source's bypass off does not remove already-earned size. With this master switch off, all sources are unrestricted.");

            if (settings.LimitDeltaGrowth)
            {
                float deltaMaxScaleMultiplier = settings.DeltaMaxScaleMultiplier;
                if (ImGui.DragFloat(
                        $"Size Limit##{id}",
                        ref deltaMaxScaleMultiplier,
                        0.1f,
                        1.00f,
                        100.00f))
                {
                    settings.DeltaMaxScaleMultiplier = Math.Max(1f, deltaMaxScaleMultiplier);
                    configuration.Save();
                }
            }

            float accumulatorDelaySeconds = settings.AccumulatorDelaySeconds;
            if (ImGui.DragFloat(
                    $"Base Release Delay (s)##{id}",
                    ref accumulatorDelaySeconds,
                    0.1f,
                    0.00f,
                    60.00f,
                    "%.1f"))
            {
                settings.AccumulatorDelaySeconds =
                    GrowthAccumulatorPacing.ValidSeconds(accumulatorDelaySeconds);
                settings.AccumulatorMaximumDelaySeconds = GrowthAccumulatorPacing.Maximum(
                    settings.AccumulatorDelaySeconds, settings.AccumulatorMaximumDelaySeconds);
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Starting accumulator delay. Zero releases damage growth on the update that detects it. Keep Delay Increase / Pulse at zero for every hit to stay immediate. Visual lerp and overshoot still animate normally.");
            float delayIncrease = settings.AccumulatorDelayIncreaseSeconds;
            if (ImGui.InputFloat($"Delay Increase / Pulse (s)##{id}", ref delayIncrease, 0, 0, "%.3f"))
            {
                settings.AccumulatorDelayIncreaseSeconds = GrowthAccumulatorPacing.ValidSeconds(delayIncrease);
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Adds this much to the next window after each growth pulse. Hits inside a window do not extend its deadline. Zero disables the increase. Each actor resets when shrinking back to normal, dying, or disabling growth. Reserve growth and heartbeats do not add steps.");
            float maximumDelay = settings.AccumulatorMaximumDelaySeconds;
            if (ImGui.InputFloat($"Maximum Release Delay (s)##{id}", ref maximumDelay, 0, 0, "%.3f"))
            {
                settings.AccumulatorMaximumDelaySeconds = GrowthAccumulatorPacing.Maximum(settings.AccumulatorDelaySeconds, maximumDelay);
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Maximum delay including Later variation when Delay Increase / Pulse is enabled. Cannot be less than the base. With increase 0, existing static timing is unchanged.");
            float recoveryDelay = settings.AccumulatorRecoveryDelaySeconds;
            if (ImGui.InputFloat($"Recovery Delay (s)##{id}", ref recoveryDelay, 0, 0, "%.3f"))
            {
                settings.AccumulatorRecoveryDelaySeconds = float.IsFinite(recoveryDelay) ? Math.Clamp(recoveryDelay, 0, 3600) : 5;
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Time without a growth pulse before the extra delay starts recovering. Every pulse restarts this wait. Unreleased hits and continuous reserve growth do not reset it. Zero starts recovery immediately between pulses.");
            float recoveryRate = settings.AccumulatorRecoveryPerSecond;
            if (ImGui.InputFloat($"Delay Recovery / Second##{id}", ref recoveryRate, 0, 0, "%.3f"))
            {
                settings.AccumulatorRecoveryPerSecond = float.IsFinite(recoveryRate) ? Math.Clamp(recoveryRate, 0, 60) : 0.5f;
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Seconds removed from the next release delay per second after Recovery Delay. Stops at Base Release Delay, including zero. An active window keeps its deadline. Zero disables recovery. Example: 0.5 removes a 3-second extra delay in 6 seconds after the wait.");
            if (ImGui.Button($"Remove Effect Cooldowns##{id}"))
            {
                settings.DeltaGrowthSoundCooldownSeconds = 0;
                settings.DeltaGrowthVfxCooldownSeconds = 0;
                settings.DeltaGrowthAnimationCooldownSeconds = 0;
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Sets growth sound, VFX and animation cooldowns to zero. These separately limit how often feedback can play. Source hit intervals, effect durations and layer restart settings stay unchanged. Set crystal frequency in Aetherytes; size drain supplies one hit per second.");
            float earlier = settings.EarlierVariation, later = settings.LaterVariation;
            if (ImGui.InputFloat($"Earlier (− s)##{id}", ref earlier, 0, 0, "%.3f"))
            {
                settings.AccumulatorEarlierSeconds = float.IsFinite(earlier) ? Math.Clamp(earlier, 0, 60) : 0;
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("How much the current delay can be shortened. Random windows never go negative; nonzero windows normally have a 0.05s minimum. Zero delay stays immediate. 0 = never earlier.");
            if (ImGui.InputFloat($"Later (+ s)##{id}", ref later, 0, 0, "%.3f"))
            {
                settings.AccumulatorLaterSeconds = float.IsFinite(later) ? Math.Clamp(later, 0, 60) : 0;
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("How much the current delay can be lengthened, bounded by Maximum Release Delay when the increase is enabled. 0 = never later. Random timing does not change overshoot duration.");
            if ((settings.EarlierVariation > 0 || settings.LaterVariation > 0) && settings.AccumulatorDelaySeconds > 0)
            {
                var range = GrowthReleaseTiming.ForSettings(settings);
                ImGui.TextDisabled($"Base release range: {range.Minimum:0.00}–{range.Maximum:0.00} s");
            }

            float bridge = settings.GrowthBridgePercent;
            if (ImGui.InputFloat($"Bridge growth (%)##{id}", ref bridge, 0, 0, "%.1f"))
            {
                settings.GrowthBridgePercent = float.IsFinite(bridge) ? Math.Clamp(bridge, 0, 500) : 0;
                configuration.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Extra earned growth: a small anticipation before release, then a slower tail from the overshoot peak onward. 25% adds 0.25x for a 1x contribution. 0 = off. Follows the source's size-limit rules; does not trigger extra pulses.");


        }

        if (ImGui.CollapsingHeader($"Overshoot##{id}"))
        {
            float growthOvershootPercent = settings.GrowthOvershootPercent;
            if (ImGui.DragFloat(
                    $"Overshoot (%)##{id}",
                    ref growthOvershootPercent,
                    1.0f,
                    0.00f,
                    500.00f,
                    "%.1f"))
            {
                settings.GrowthOvershootPercent =
                    Math.Clamp(growthOvershootPercent, 0f, 500f);
                configuration.Save();
            }

            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Temporary surge on top of continuous growth. Speed controls the underlying size lerp. Duration controls the whole added pulse.");

            if (settings.GrowthOvershootPercent > 0f)
            {
                float smallBoost = settings.GrowthOvershootSmallBoost;
                if (ImGui.DragFloat($"Small Growth Boost##{id}", ref smallBoost, 0.1f, 1f, 100f, "%.1fx"))
                {
                    settings.GrowthOvershootSmallBoost = Math.Clamp(smallBoost, 1f, 100f);
                    configuration.Save();
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Extra overshoot for small releases. 1x disables the boost.");
                float boostRange = settings.GrowthOvershootBoostRangePercent;
                if (ImGui.DragFloat($"Boost Range (%)##{id}", ref boostRange, 0.1f, 0.01f, 100f, "%.2f"))
                {
                    settings.GrowthOvershootBoostRangePercent = Math.Clamp(boostRange, 0.01f, 100f);
                    configuration.Save();
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("New growth as % of the growth reference size where the extra boost is halved. Higher extends the boost to larger releases.");

                float duration = settings.OvershootDuration;
                if (ImGui.InputFloat($"Overshoot duration (s)##{id}", ref duration, 0, 0, "%.3f"))
                {
                    settings.GrowthOvershootDurationSeconds = float.IsFinite(duration) ? Math.Clamp(duration, .1f, 20f) : .7f;
                    configuration.Save();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Total rise and return time. New pulses add to those still playing; release interval and variation never shorten this animation.");
                float risePortion = settings.GrowthOvershootRisePercent;
                if (ImGui.InputFloat($"Rise portion (%)##{id}", ref risePortion, 0, 0, "%.1f"))
                {
                    settings.GrowthOvershootRisePercent = float.IsFinite(risePortion) ? Math.Clamp(risePortion, 1f, 99f) : 30f;
                    configuration.Save();
                }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Share of total duration used to rise, from 1–99%. Return always uses the remaining time. Default: 30% rise, 70% return.");
                float riseTime = settings.OvershootDuration * settings.GrowthOvershootRisePercent / 100f;
                ImGui.TextDisabled($"Rise: {riseTime:0.000} s | Return: {settings.OvershootDuration - riseTime:0.000} s");


            }


        }

        if (ImGui.CollapsingHeader($"Shrink & Height##{id}"))
        {
            float ambientShrinkRate = settings.AmbientShrinkRate;
            if (ImGui.DragFloat(
                    $"Ambient Shrink Per Second##{id}",
                    ref ambientShrinkRate,
                    0.01f,
                    0.00f,
                    10.00f))
            {
                settings.AmbientShrinkRate = Math.Max(0f, ambientShrinkRate);
                configuration.Save();
            }

            float outOfCombatDecayMultiplier = settings.OutOfCombatDecayMultiplier;
            if (ImGui.DragFloat(
                    $"Out-of-Combat Shrink##{id}",
                    ref outOfCombatDecayMultiplier,
                    0.5f,
                    1.00f,
                    100.00f))
            {
                settings.OutOfCombatDecayMultiplier = Math.Max(1f, outOfCombatDecayMultiplier);
                configuration.Save();
            }

            bool sitEnabled = settings.EnableSitHeightOffset;
            if (ImGui.Checkbox($"Sit Height Offset##{id}", ref sitEnabled))
            { settings.EnableSitHeightOffset = sitEnabled; configuration.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Replace normal flat height while sitting on the ground or in a chair. An enabled emote height takes priority. Growth height stays unchanged.");
            if (sitEnabled)
            {
                ImGui.SameLine();
                float sitHeight = settings.SitHeightOffset;
                ImGui.SetNextItemWidth(100f);
                if (ImGui.InputFloat($"##sit-height-{id}", ref sitHeight, 0, 0, "%.3f"))
                { settings.SitHeightOffset = PoseHeightOffset.Clamp(sitHeight); configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Flat root Y offset. Negative lowers; zero is valid. Not multiplied by size.");
            }

            bool enableDeltaHeightOffset = settings.EnableDeltaHeightOffset;
            if (ImGui.Checkbox($"Enable Growth Height Offset##{id}", ref enableDeltaHeightOffset))
            {
                settings.EnableDeltaHeightOffset = enableDeltaHeightOffset;
                configuration.Save();
            }

            if (settings.EnableDeltaHeightOffset)
            {
                float deltaHeightOffsetPerScale = settings.DeltaHeightOffsetPerScale;
                if (ImGui.DragFloat(
                        $"Height Offset Per Extra 1x##{id}",
                        ref deltaHeightOffsetPerScale,
                        0.01f,
                        0.00f,
                        5.00f))
                {
                    settings.DeltaHeightOffsetPerScale = Math.Max(0f, deltaHeightOffsetPerScale);
                    configuration.Save();
                }
            }

        }

        if (ImGui.CollapsingHeader($"Growth Sound##{id}"))
        {
            bool enableDeltaGrowthSound = settings.EnableDeltaGrowthSound;
            if (ImGui.Checkbox($"Enable Growth Sound##{id}", ref enableDeltaGrowthSound))
            {
                settings.EnableDeltaGrowthSound = enableDeltaGrowthSound;
                configuration.Save();
            }

            if (settings.EnableDeltaGrowthSound)
            {

                string deltaGrowthSoundPath = settings.DeltaGrowthSoundPath;
                if (ImGui.InputText(
                        $"Growth SCD Path##{id}",
                        ref deltaGrowthSoundPath,
                        256))
                {
                    settings.DeltaGrowthSoundPath = deltaGrowthSoundPath;
                    growthSoundTestResult = string.Empty;
                    configuration.Save();
                }

                float deltaGrowthSoundVolume = settings.DeltaGrowthSoundVolume;
                if (ImGui.DragFloat(
                        $"Growth Sound Volume##{id}",
                        ref deltaGrowthSoundVolume,
                        0.01f,
                        0.00f,
                        20.00f))
                {
                    settings.DeltaGrowthSoundVolume =
                        Math.Clamp(deltaGrowthSoundVolume, 0f, 20f);
                    growthSoundTestResult = string.Empty;
                    configuration.Save();
                }

                bool sizeVolume = settings.DeltaGrowthSoundSizeDrivenVolume;
                if (ImGui.Checkbox($"Louder With Size##growth-sound-{id}", ref sizeVolume))
                { settings.DeltaGrowthSoundSizeDrivenVolume = sizeVolume; configuration.Save(); }
                if (settings.DeltaGrowthSoundSizeDrivenVolume)
                {
                    float gain = settings.DeltaGrowthSoundVolumeGainPerScale;
                    if (ImGui.SliderFloat($"Volume Gain per 1x##growth-sound-{id}", ref gain, 0f, 20f, "%.2fx"))
                    { settings.DeltaGrowthSoundVolumeGainPerScale = gain; configuration.Save(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Fraction of base volume added per extra 1x size. 0.25 adds 25%.");
                    float maximum = settings.DeltaGrowthSoundMaximumVolume;
                    if (ImGui.SliderFloat($"Maximum Volume##growth-sound-{id}", ref maximum, 0f, 20f, "%.2fx"))
                    { settings.DeltaGrowthSoundMaximumVolume = maximum; configuration.Save(); }
                }
                bool sizeRate = settings.DeltaGrowthSoundSizeDrivenRate;
                if (ImGui.Checkbox($"Lower Pitch With Size##growth-sound-{id}", ref sizeRate))
                { settings.DeltaGrowthSoundSizeDrivenRate = sizeRate; configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Slows the growth SCD at its starting settled size. Also lengthens the sound.");
                if (settings.DeltaGrowthSoundSizeDrivenRate)
                {
                    float drop = settings.DeltaGrowthSoundRateDropPerScale;
                    if (ImGui.SliderFloat($"Rate Drop per 1x##growth-sound-{id}", ref drop, 0f, 1f, "%.2f"))
                    { settings.DeltaGrowthSoundRateDropPerScale = drop; configuration.Save(); }
                    float minimum = settings.DeltaGrowthSoundMinimumRate;
                    if (ImGui.SliderFloat($"Minimum Rate##growth-sound-{id}", ref minimum, 0.1f, 1f, "%.2fx"))
                    { settings.DeltaGrowthSoundMinimumRate = minimum; configuration.Save(); }
                }
                int deltaGrowthSoundIndex = settings.DeltaGrowthSoundIndex;
                if (ImGui.DragInt(
                        $"SCD Sound Index##{id}",
                        ref deltaGrowthSoundIndex,
                        1f,
                        0,
                        255))
                {
                    settings.DeltaGrowthSoundIndex = Math.Max(0, deltaGrowthSoundIndex);
                    growthSoundTestResult = string.Empty;
                    configuration.Save();
                }

                float deltaGrowthSoundCooldown =
                    settings.DeltaGrowthSoundCooldownSeconds;
                if (ImGui.DragFloat(
                        $"Cooldown (s)##sound-{id}",
                        ref deltaGrowthSoundCooldown,
                        0.05f,
                        0.00f,
                        10.00f,
                        "%.2f"))
                {
                    settings.DeltaGrowthSoundCooldownSeconds =
                        Math.Clamp(deltaGrowthSoundCooldown, 0f, 60f);
                    configuration.Save();
                }


                if (ImGui.Button($"Test Sound at Yourself##{id}"))
                {
                    growthSoundTestResult = plugin.TestDeltaGrowthSound(settings);
                    growthSoundTestSucceeded =
                        growthSoundTestResult.StartsWith("Playback request accepted", StringComparison.Ordinal);
                }

                if (growthSoundTestResult.Length > 0)
                {
                    ImGui.TextColored(
                        growthSoundTestSucceeded
                            ? new Vector4(0.35f, 1f, 0.45f, 1f)
                            : new Vector4(1f, 0.35f, 0.35f, 1f),
                        growthSoundTestResult);
                }
            }

        }

        if (ImGui.CollapsingHeader($"Growth Pulse VFX##{id}"))
        {
            bool enableDeltaGrowthVfx = settings.EnableDeltaGrowthVfx;
            if (ImGui.Checkbox(
                    $"Enable Pulse VFX##{id}",
                    ref enableDeltaGrowthVfx))
            {
                settings.EnableDeltaGrowthVfx = enableDeltaGrowthVfx;
                configuration.Save();
            }

            if (settings.EnableDeltaGrowthVfx)
            {

                string deltaGrowthVfxPath = settings.DeltaGrowthVfxPath;
                if (ImGui.InputText(
                        $"Growth AVFX Path##{id}",
                        ref deltaGrowthVfxPath,
                        256))
                {
                    settings.DeltaGrowthVfxPath = deltaGrowthVfxPath;
                    growthVfxTestResult = string.Empty;
                    configuration.Save();
                }

                float deltaGrowthVfxDuration =
                    settings.DeltaGrowthVfxDurationSeconds;
                if (ImGui.DragFloat(
                        $"Duration (s)##{id}",
                        ref deltaGrowthVfxDuration,
                        0.05f,
                        0.05f,
                        300.00f,
                        "%.2f"))
                {
                    settings.DeltaGrowthVfxDurationSeconds =
                        Math.Clamp(deltaGrowthVfxDuration, 0.05f, 300f);
                    configuration.Save();
                }

                bool restartMain = settings.DeltaGrowthVfxRestart;
                if (ImGui.Checkbox($"Restart on Pulse##main-{id}", ref restartMain))
                { settings.DeltaGrowthVfxRestart = restartMain; configuration.Save(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Disable to let this layer finish before a later pulse can play it again.");
                settings.ValidateGrowthLayers();
                ImGui.PushID($"GrowthLayers-{id}");
                for (int i = 0; i < settings.AdditionalGrowthVfxPaths.Count; i++)
                {
                    ImGui.PushID(i);
                    string layer = settings.AdditionalGrowthVfxPaths[i];
                    if (ImGui.InputText("Layer AVFX", ref layer, 512))
                    { settings.AdditionalGrowthVfxPaths[i] = layer; configuration.Save(); }
                    ImGui.SameLine();
                    bool remove = ImGui.SmallButton("Remove");
                    float seconds = settings.AdditionalGrowthVfxDurations[i];
                    if (ImGui.DragFloat("Duration (s)", ref seconds, 0.05f, 0.05f, 300f, "%.2f"))
                    { settings.AdditionalGrowthVfxDurations[i] = Math.Clamp(seconds, 0.05f, 300f); configuration.Save(); }
                    bool restart = settings.AdditionalGrowthVfxRestart[i];
                    if (ImGui.Checkbox("Restart on Pulse", ref restart))
                    { settings.AdditionalGrowthVfxRestart[i] = restart; configuration.Save(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Disable to let this layer finish before a later pulse can play it again.");
                    if (remove)
                    {
                        settings.AdditionalGrowthVfxPaths.RemoveAt(i);
                        settings.AdditionalGrowthVfxDurations.RemoveAt(i);
                        settings.AdditionalGrowthVfxRestart.RemoveAt(i--);
                        configuration.Save();
                    }
                    ImGui.Separator();
                    ImGui.PopID();
                }
                ImGui.BeginDisabled(settings.AdditionalGrowthVfxPaths.Count >= 15);
                if (ImGui.Button("+ Layer"))
                { settings.AdditionalGrowthVfxPaths.Add(string.Empty); settings.ValidateGrowthLayers(); configuration.Save(); }
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("All filled layers play together per growth pulse. Up to 16 effects including the main path; independent durations; shared scale and cooldown. An AVFX can finish naturally before its removal time.");
                ImGui.PopID();

                float deltaGrowthVfxCooldown =
                    settings.DeltaGrowthVfxCooldownSeconds;
                if (ImGui.DragFloat(
                        $"Cooldown (s)##vfx-{id}",
                        ref deltaGrowthVfxCooldown,
                        0.05f,
                        0.00f,
                        60.00f,
                        "%.2f"))
                {
                    settings.DeltaGrowthVfxCooldownSeconds =
                        Math.Clamp(deltaGrowthVfxCooldown, 0f, 60f);
                    configuration.Save();
                }

                if (ImGui.Button($"Test VFX at Yourself##{id}"))
                {
                    growthVfxTestResult = plugin.TestDeltaGrowthVfx(settings);
                    growthVfxTestSucceeded =
                        growthVfxTestResult.StartsWith(
                            "Actor-root VFX created",
                            StringComparison.Ordinal);
                }

                if (growthVfxTestResult.Length > 0)
                {
                    ImGui.TextColored(
                        growthVfxTestSucceeded
                            ? new Vector4(0.35f, 1f, 0.45f, 1f)
                            : new Vector4(1f, 0.35f, 0.35f, 1f),
                        growthVfxTestResult);
                }
            }

        }

        if (id is not ("self" or "players")) return;

        if (ImGui.CollapsingHeader($"Growth Animation##{id}"))
        {
            if (plugin.GrowthAnimationError is { } animationError)
            {
                ImGui.TextDisabled("Animation paused");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(animationError);
                ImGui.SameLine();
                if (ImGui.SmallButton($"Retry animation##{id}")) plugin.RetryGrowthAnimation();
            }
            bool enableDeltaGrowthAnimation = settings.EnableDeltaGrowthAnimation;
            if (ImGui.Checkbox(
                    $"Enable Animation##{id}",
                    ref enableDeltaGrowthAnimation))
            {
                settings.EnableDeltaGrowthAnimation = enableDeltaGrowthAnimation;
                configuration.Save();
            }

            if (settings.EnableDeltaGrowthAnimation)
            {


                var choices = settings.GetGrowthAnimationChoices();
                ImGui.PushID($"GrowthAnimationPool-{id}");
                for (int i = 0; i < choices.Count; i++)
                {
                    ImGui.PushID(i);
                    var choice = choices[i];
                    string path = choice.Path;
                    if (ImGui.InputText("TMB Path", ref path, 512))
                    { choice.Path = path; configuration.Save(); }
                    float available = 100f;
                    for (int j = 0; j < choices.Count; j++)
                        if (j != i) available -= choices[j].ChancePercent;
                    float chance = choice.ChancePercent;
                    if (ImGui.DragFloat("Chance", ref chance, 0.5f, 0f, Math.Max(0f, available), "%.1f%%"))
                    { choice.ChancePercent = Math.Clamp(chance, 0f, Math.Max(0f, available)); configuration.Save(); }
                    if (ImGui.SmallButton("Test"))
                    {
                        growthAnimationTestResult = plugin.TestDeltaGrowthAnimation(settings, choice.Path);
                        growthAnimationTestSucceeded = growthAnimationTestResult.StartsWith("Animation timeline", StringComparison.Ordinal);
                    }
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Remove"))
                    { choices.RemoveAt(i--); configuration.Save(); }
                    ImGui.PopID();
                }
                float remaining = 100f;
                foreach (var choice in choices) remaining -= choice.ChancePercent;
                if (ImGui.Button("+"))
                { choices.Add(new GrowthAnimationChoice { ChancePercent = Math.Max(0f, remaining) }); configuration.Save(); }
                ImGui.SameLine();
                ImGui.TextUnformatted($"None: {Math.Max(0f, remaining):0.0}%");
                ImGui.PopID();

                float deltaGrowthAnimationCooldown =
                    settings.DeltaGrowthAnimationCooldownSeconds;
                if (ImGui.DragFloat(
                        $"Cooldown (s)##animation-{id}",
                        ref deltaGrowthAnimationCooldown,
                        0.05f,
                        0.00f,
                        60.00f,
                        "%.2f"))
                {
                    settings.DeltaGrowthAnimationCooldownSeconds =
                        Math.Clamp(deltaGrowthAnimationCooldown, 0f, 60f);
                    configuration.Save();
                }

                if (ImGui.Button($"Test Animation on Yourself##{id}"))
                {
                    growthAnimationTestResult =
                        plugin.TestDeltaGrowthAnimation(settings);
                    growthAnimationTestSucceeded =
                        growthAnimationTestResult.StartsWith(
                            "Animation timeline",
                            StringComparison.Ordinal);
                }

                if (growthAnimationTestResult.Length > 0)
                {
                    ImGui.TextColored(
                        growthAnimationTestSucceeded
                            ? new Vector4(0.35f, 1f, 0.45f, 1f)
                            : new Vector4(1f, 0.35f, 0.35f, 1f),
                        growthAnimationTestResult);
                }
            }
        }
    }
}
