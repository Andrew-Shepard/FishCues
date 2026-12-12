using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace FishCues
{
    /// <summary>
    /// Two audio cues, nothing else: a plink when a fish bites, and a tone for as long as the hooked
    /// fish is struggling - silence means it is calm, so you never have to look at the float.
    /// Read-only: it patches nothing that touches stamina, line length or catches, so fishing stays
    /// vanilla and it is safe on vanilla servers.
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class FishCuesPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "online.buddycloud.fishcues";
        public const string PluginName = "FishCues";
        public const string PluginVersion = "0.1.2";

        internal static ManualLogSource Log;
        internal static FishCuesPlugin Self;

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<string> PlinkClip;
        internal static ConfigEntry<float> PlinkVolume;
        internal static ConfigEntry<string> StruggleClip;
        internal static ConfigEntry<float> StruggleVolume;
        internal static ConfigEntry<float> StrugglePitch;

        private AudioSource _plinkSource;
        private AudioSource _toneSource;
        private string _plinkName;
        private string _struggleName;

        // Used when a configured name does not exist, so a typo silences a cue rather than killing it.
        // The Fishing_BaitSplash set belongs to the fishing rod's own prefab bundle, i.e. it is
        // resident wherever fishing works - which the area/ambience splashes are not.
        private static readonly string[] PlinkFallbacks =
            { "Splash_Water_Small3", "Splash_Water_Small1", "Fishing_BaitSplash1", "Fishing_BaitSplash2",
              "Fishing_BaitSplash3", "Fishing_BaitSplash4", "UI_Craft_Finish_01" };
        // Above 1.0 is deliberate: a plain BepInEx float entry is capped at 1.0, which would strand
        // quiet clips at their own level. The struggle groan records near -47 dBFS, so unity gain is
        // not loud enough to hear over surf. 2.5 keeps its loudest sample far under clipping.
        internal const float MaxGain = 2.5f;
        // Pitch is tape-style: it shifts the clip AND its length, so cycle = clip length / pitch.
        // 3.0 turns the 4.34 s default groan into a 1.45 s cycle, which is the difference between a
        // cue that breathes and one that leaves 2.3 s of false calm hanging in the middle.
        internal const float MinPitch = 0.5f;
        internal const float MaxPitch = 3.0f;
        private static readonly string[] StruggleFallbacks =
            { "Amb_WindingTunnel_OneShots_WoodTension_05", "Amb_WindingTunnel_OneShots_RootTension_02",
              "Items_Bathtub_Bubbles_Loop", "Tar_Bubble_Loop" };
        private static readonly HashSet<string> Warned = new HashSet<string>();

        private void Awake()
        {
            Log = Logger;
            Self = this;

            Enabled = Config.Bind("General", "Enabled", true,
                "Play the fishing audio cues.");
            PlinkClip = Config.Bind("General", "PlinkClip", "Fishing_BaitSplash1",
                "Name of any vanilla game sound to play when a fish bites. Defaults to the rod's own bait-splash: the sound bait makes hitting the water, and the one vanilla sound guaranteed to be loaded wherever fishing works (the old default, the swamp splash Splash_Water_Small2, lives in an ambience bundle the game may not have loaded - it stays first in the fallback list). Free text: the game holds thousands of sounds.");
            PlinkVolume = Config.Bind("General", "PlinkVolume", 0.15f,
                "Volume of the 'plink' played when a fish bites (0 disables just the plink). The splash peaks near 0 dBFS so it reads louder than the number: 0.3 is +6 dB, 0.1 -3.5 dB.");
            StruggleClip = Config.Bind("General", "StruggleClip", "Amb_WindingTunnel_OneShots_RootTension_03",
                "Looped sound played while the hooked fish struggles. Defaults to a Mistlands root-tension groan: 4.34 s per cycle, of which about 2.6 s is quiet, so the cue breathes rather than drone. Area ambience is only resident once the game has loaded that area - if the name is not found you drop to the next sound in the mod's fallback list, and the mod keeps re-checking so the cue starts by itself as soon as the sound loads. One warning line lands in BepInEx\\LogOutput.txt either way. The old default, Items_Bathtub_Bubbles_Loop, is third in that list.");
            StruggleVolume = Config.Bind("General", "StruggleVolume", 1.55f,
                new ConfigDescription(
                    "Gain on the struggle tone. 1.0 is the clip's own level; the default groan records at -46.6 dBFS, so 1.55 (+3.8 dB) is what puts it where the bubbles sat. 0 disables just the tone. Silence still means the fish is calm, but note this clip leaves about 2.6 s of each 4.34 s cycle quiet - that hush is the file, not a calm fish.",
                    new AcceptableValueRange<float>(0f, MaxGain)));
            StrugglePitch = Config.Bind("General", "StrugglePitch", 3.0f,
                new ConfigDescription(
                    "Pitch of the struggle tone. Tape-style, so it shortens the loop as it goes up: the default 4.34 s groan cycles every 4.34 s at 1.0, 2.29 s at 1.89, 1.45 s at 3.0. Level does not move with pitch, so re-check StruggleVolume by ear after changing it. Raise it if the tone hides under water and wind - wind sits near 2 kHz, so a higher pitch cuts through.",
                    new AcceptableValueRange<float>(MinPitch, MaxPitch)));

            Harmony.CreateAndPatchAll(typeof(FishCuesPlugin).Assembly, PluginGuid);
            Log.LogInfo($"{PluginName} {PluginVersion}: plink on the bite, tone while the fish struggles.");
        }

        private void Update()
        {
            try
            {
                EnsureSources();

                if (!Enabled.Value || StruggleVolume.Value <= 0f)
                {
                    StopTone();
                    return;
                }

                Player player = Player.m_localPlayer;
                if (player == null)
                {
                    StopTone();
                    return;
                }

                Fish fish = MyCatch(player);
                if (fish != null && fish.IsEscaping())
                    StartTone();
                else
                    StopTone();
            }
            catch (Exception e)
            {
                WarnOnce("Update", e);
            }
        }

        private void OnDestroy()
        {
            StopTone();
        }

        private void EnsureSources()
        {
            if (_plinkSource == null)
            {
                _plinkSource = gameObject.AddComponent<AudioSource>();
                _plinkSource.playOnAwake = false;
                _plinkSource.loop = false;
                _plinkSource.spatialBlend = 0f;          // 2D: we are the only listener
            }
            if (_toneSource == null)
            {
                _toneSource = gameObject.AddComponent<AudioSource>();
                _toneSource.playOnAwake = false;
                _toneSource.loop = true;
                _toneSource.spatialBlend = 0f;
            }
            RefreshClips();
            // The mixer only exists after the main menu is up; keep trying until it is.
            if (AudioMan.instance != null)
            {
                if (_plinkSource.outputAudioMixerGroup == null)
                    _plinkSource.outputAudioMixerGroup = AudioMan.instance.m_guiMixer;
                if (_toneSource.outputAudioMixerGroup == null)
                    _toneSource.outputAudioMixerGroup = AudioMan.instance.m_guiMixer;
            }
        }

        /// <summary>
        /// Look the configured sounds up in the game's own clips, and redo it if a name is edited in the
        /// config while playing. Missing names leave that one cue silent, with one warning in the log.
        /// </summary>
        private void RefreshClips()
        {
            if (_plinkSource.clip == null ||
                !string.Equals(_plinkName, PlinkClip.Value, StringComparison.OrdinalIgnoreCase))
            {
                _plinkName = PlinkClip.Value;
                _plinkSource.clip = Clips.Find(_plinkName, PlinkFallbacks);
                if (_plinkSource.clip == null)
                {
                    Clips.WarnMissing("bite", "PlinkClip", _plinkName);
                }
            }
            if (_toneSource.clip == null ||
                !string.Equals(_struggleName, StruggleClip.Value, StringComparison.OrdinalIgnoreCase))
            {
                _struggleName = StruggleClip.Value;
                _toneSource.clip = Clips.Find(_struggleName, StruggleFallbacks);
                if (_toneSource.clip == null)
                {
                    Clips.WarnMissing("struggle", "StruggleClip", _struggleName);
                }
            }
        }

        private void StartTone()
        {
            if (_toneSource.clip == null)
            {
                return;
            }
            _toneSource.volume = Mathf.Clamp(StruggleVolume.Value, 0f, MaxGain);
            _toneSource.pitch = Mathf.Clamp(StrugglePitch.Value, MinPitch, MaxPitch);
            if (!_toneSource.isPlaying)
            {
                _toneSource.Play();
                Log.LogDebug("Struggle tone on.");
            }
        }

        private void StopTone()
        {
            if (_toneSource != null && _toneSource.isPlaying)
            {
                _toneSource.Stop();
                Log.LogDebug("Struggle tone off.");
            }
        }

        /// <summary>Our float's hooked fish, or null. Never another player's - see IsMine.</summary>
        private static Fish MyCatch(Player player)
        {
            foreach (FishingFloat ff in FishingFloat.GetAllInstances())
            {
                if (!IsMine(ff, player))
                    continue;
                Fish fish = ff.GetCatch();
                if (fish != null)
                    return fish;
            }
            return null;
        }

        /// <summary>
        /// The float's ZDO stores who cast it, which is how the game itself decides ownership. Without
        /// this we would also cue on fish biting someone else's float on a multiplayer server.
        /// </summary>
        internal static bool IsMine(FishingFloat ff, Player player)
        {
            if (ff == null || ff.m_nview == null || !ff.m_nview.IsValid())
                return false;
            return ff.m_nview.GetZDO().GetLong(ZDOVars.s_rodOwner, 0L) == player.GetZDOID().UserID;
        }

        internal static void Plink()
        {
            try
            {
                FishCuesPlugin self = Self;
                if (self == null || !Enabled.Value || PlinkVolume.Value <= 0f)
                    return;
                self.EnsureSources();
                if (self._plinkSource != null && self._plinkSource.clip != null)
                {
                    self._plinkSource.PlayOneShot(self._plinkSource.clip, Mathf.Clamp01(PlinkVolume.Value));
                    Log.LogDebug("Bite plink.");
                }
            }
            catch (Exception e)
            {
                WarnOnce("Plink", e);
            }
        }

        /// <summary>Log a given failure once, not sixty times a second.</summary>
        internal static void WarnOnce(string key, Exception e)
        {
            if (!Warned.Add(key))
                return;
            Log.LogWarning($"FishCues: {key} failed ({e.GetType().Name}: {e.Message}). That cue is disabled; the game is unaffected.");
            Log.LogDebug(e.ToString());
        }
    }
}
