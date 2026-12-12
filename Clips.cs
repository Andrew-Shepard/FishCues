using System;
using System.Collections.Generic;
using UnityEngine;

namespace FishCues
{
    /// <summary>
    /// Resolves sound names to the game's own AudioClips, so the mod ships no audio assets at all.
    ///
    /// Synthesising clips in code is not an option here: AudioClip.Create/SetData take Span&lt;T&gt;
    /// overloads in Unity 6, and a net472 compile against the .NET Framework targeting pack has no
    /// System.Span&lt;T&gt;, so it fails with CS0518 before the game is even involved. Using the game's
    /// own sounds is also leaner and blends with the mix instead of fighting it.
    /// </summary>
    internal static class Clips
    {
        // A miss only triggers a rescan at most this often. FindObjectsOfTypeAll is a full resource
        // sweep, so it must not run every frame; 30 s is quick enough that a sound which loads a
        // minute into the session is heard in the same session, slow enough to stay off the frame time.
        private const float RescanSeconds = 30f;

        private static Dictionary<string, AudioClip> _byName;
        private static float _nextScan;
        private static readonly HashSet<string> Warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Clip named <paramref name="preferred"/>, else the first fallback that exists, else null.
        /// Names are the game's asset names (the file name without extension), case-insensitive.
        ///
        /// A miss is not final: the game loads asset bundles lazily, so an ambience or object sound
        /// is only resident once its area or prefab has loaded. When nothing matches, the index is
        /// rebuilt (gated by <see cref="RescanSeconds"/>) and the search is repeated once, so a
        /// clip that appears later in the session is picked up without a restart.
        /// </summary>
        public static AudioClip Find(string preferred, params string[] fallbacks)
        {
            AudioClip hit = Search(preferred, fallbacks);
            if (hit != null)
            {
                return hit;
            }
            if (Time.time >= _nextScan)
            {
                _nextScan = Time.time + RescanSeconds;
                Scan();
                hit = Search(preferred, fallbacks);
            }
            return hit;
        }

        /// <summary>
        /// Tell the user once per cue. An unknown name must not be silent, because the obvious guess
        /// would then be "the mod is broken" rather than "that sound does not exist" - but the wording
        /// must also not claim finality, because the mod keeps looking.
        /// </summary>
        public static void WarnMissing(string role, string configKey, string preferred)
        {
            if (Warned.Add(role) && FishCuesPlugin.Log != null)
            {
                FishCuesPlugin.Log.LogWarning(
                    $"FishCues: no game sound called '{preferred}' is loaded yet, so the {role} cue is silent for now. " +
                    $"The game loads sounds lazily, so FishCues re-checks every {RescanSeconds:0} s and the cue starts by itself " +
                    $"as soon as that sound appears. If it stays silent, set {configKey} to any sound name from the game.");
            }
        }

        private static AudioClip Search(string preferred, string[] fallbacks)
        {
            AudioClip hit = Get(preferred);
            if (hit != null)
            {
                return hit;
            }
            if (fallbacks != null)
            {
                foreach (string name in fallbacks)
                {
                    hit = Get(name);
                    if (hit != null)
                    {
                        return hit;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// One name, and drop the entry if the clip was destroyed underneath us - Unity objects
        /// compare == null once destroyed, and a dead entry would otherwise shadow every rescan.
        /// </summary>
        private static AudioClip Get(string name)
        {
            Dictionary<string, AudioClip> map = _byName;
            if (map == null || string.IsNullOrWhiteSpace(name))
            {
                return null;
            }
            name = name.Trim();
            if (!map.TryGetValue(name, out AudioClip clip))
            {
                return null;
            }
            if (clip == null)
            {
                map.Remove(name);
                return null;
            }
            return clip;
        }

        /// <summary>
        /// Index every AudioClip the game currently holds. Runs only while a lookup is still missing
        /// and at most once per <see cref="RescanSeconds"/>; once both cues resolve, Find stops
        /// calling this and the sweep cost disappears.
        /// </summary>
        private static void Scan()
        {
            AudioClip[] all = Resources.FindObjectsOfTypeAll<AudioClip>();
            if (all == null || all.Length == 0)
            {
                return;
            }
            var map = new Dictionary<string, AudioClip>(all.Length, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < all.Length; i++)
            {
                AudioClip clip = all[i];
                if (clip != null && !string.IsNullOrEmpty(clip.name) && !map.ContainsKey(clip.name))
                {
                    map[clip.name] = clip;
                }
            }
            _byName = map;
            FishCuesPlugin.Log?.LogDebug($"FishCues: indexed {map.Count} game sounds.");
        }
    }
}