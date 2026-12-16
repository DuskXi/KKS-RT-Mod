// KKS RT Bridge: the numbers the render bot puts beside each picture and each burst frame (tools/rtbot, BotServer.PluginStats:
// any loaded plugin's public static class BotStats with Snapshot()). The bot's needs (2026-11-04): statistics aligned to the
// frames instead of read from the game's log by time marks. The bridge's own here; its other parts (the liquid system, the
// skin) add theirs through Providers, each a function returning its numbers by name (in SI units, the name saying the unit).
using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKSRTBridge
{
    public static class BotStats
    {
        // registered once by a part of the plugin: () => new Dictionary<string, object> { { "liquidParticles", n }, ... }
        public static readonly List<Func<IDictionary<string, object>>> Providers = new List<Func<IDictionary<string, object>>>();

        public static IDictionary<string, object> Snapshot()
        {
            var numbers = new Dictionary<string, object>
            {
                { "version", RtBridgePlugin.Version },
                { "frame", Time.frameCount },
                { "gameTime", Time.time },
                { "cameraExposure", Shader.GetGlobalFloat("_KKSU_CameraExposure") },
                { "unifiedLive", Shader.GetGlobalVector("_KKSU_Unified").x > 0.5f },
                { "mirroredSky", RtBridgePlugin.MirroredSkyNow }, // 2026-12-12: the sky's brightness in reflections (a dome's, where one stands)
            };
            try
            {
                numbers["rayTracingGpuMs"] = Native.RTB_GetGpuMs();
                // 2026-11-13 (review): the indirect light's rays per texel as sent (they follow the GPU budget), so a picture
                // can be reproduced and an A/B read against what each arm actually traced
                numbers["indirectRays"] = RtBridgePlugin.IndirectRaysNow;
            }
            catch (Exception)
            {
                // the native part not loaded
            }
            foreach (Func<IDictionary<string, object>> provider in Providers)
            {
                try
                {
                    foreach (KeyValuePair<string, object> pair in provider())
                        numbers[pair.Key] = pair.Value;
                }
                catch (Exception e)
                {
                    numbers["providerError"] = e.Message;
                }
            }
            return numbers;
        }
    }
}
