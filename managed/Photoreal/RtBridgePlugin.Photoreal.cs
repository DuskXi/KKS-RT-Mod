// KKS RT Bridge: the photoreal style's camera (docs/release/拟真风格.md P1) - its white balance and its incident-light meter.
// The response curve and the lens are in CameraTonemap (curve 4); the reflected-light meter's fallback in OnSceneMeter.
//
// The light falling on the subject: the main line's incident light at the nearest character's chest on a surface facing the
// camera (IncidentLightAtProbe: the light around from the probe volume 15 cm towards the camera, lights 0 - 3 each by its own
// rays' reach at that probe times the cosine; units as drawn - what a white Lambertian surface shows before the camera's
// exposure, x DrawnToLux for lux). While the probe volume has no answer there yet (a new scene, new probes) the estimate
// over the characters (EstimateLightOnCharacters: lights where they stand, the light around averaged over their texels).
//
// White balance: a camera's auto white balance as measured (Middlebury's registered ColorChecker pairs, checker24s, six
// cameras with their auto white balance - A. Chakrabarti, D. Scharstein, T. Zickler, "An empirical camera model for Internet
// color vision", BMVC 2009; tools/photoreal): under 3200 K tungsten the neutral patches kept b* +10.7 to +23.2 (median about
// +17) where an uncorrected 18 % grey under that light shows +29 against D65's white - the cameras took away about 0.4 of the
// cast and left the rest (a lamp-lit room stays warm). Daylight (5500 K) and cooler taken away fully (CameraWhiteDegree).
//
// Exposure: an incident-light meter at the subject (ISO 2720's incident calibration: an 18 % grey card at the subject comes
// out at mid grey), the card facing the camera. What a portrait photographer measures; the face priority of a camera's
// metering aims at the same. Without characters on screen the reflected-light average (OnSceneMeter). The white balance
// reads the same light: the light on the side of the subject the camera sees.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKSRTBridge
{
    public partial class RtBridgePlugin
    {
        private Vector3 _photoWhiteGain = Vector3.one;
        private Vector3 _photoWhiteTarget = Vector3.one; // 2026-11-18: BotStats only (whiteChange)
        private float _photoCct, _photoDegree, _photoWhiteLogAt;
        private bool _photoFromProbe; // the last subject light from the main line's probe (else the estimate)
        private float[] _photoMax; // the scene meter's cells: the brightest channel after the camera's white balance (OnSceneMeter)
        private int[] _photoOrder;

        // the camera curve's L* 95 (CameraTonemap CameraGrey: 93.8 at 2.5 stops over 18 % grey, 100 at 3.2): 2.64 stops over
        private static readonly float PhotoWhite = 0.18f * Mathf.Pow(2f, 2.64f);

        // 2026-11-13 (the photoreal shader over-exposed as a whole; incident metering with highlight protection; renders/20261112_213706_photoreal_camera:
        // the H room at night metered at her chest put the cream walls by the lamp at L* 95 - 98, a tenth of the picture past
        // L* 95, its median L* 82): the stops a camera's auto exposure takes off its meter to keep the highlights - the brightest
        // fiftieth of the picture (by the meter's weights: centre-weighted, the characters first), its brightest channel, at
        // most at the curve's L* 95, by at most [Photoreal] Highlight protection (stops). Past what that range holds by a further
        // stop the highlight is a lamp or daylight through a window, which a camera exposing for the room lets go: the
        // protection eases off over that stop (no jump)
        private float PhotorealHighlights(float exposed, float range, int count, double totalWeight)
        {
            float most = _photoHighlights.Value;
            if (most <= 0f || _photoMax == null || _eyeWeight == null || count < 16)
                return 0f;
            if (_photoOrder == null || _photoOrder.Length < _photoMax.Length)
                _photoOrder = new int[_photoMax.Length];
            for (int i = 0; i < count; i++)
                _photoOrder[i] = i;
            float[] m = _photoMax;
            Array.Sort(_photoOrder, 0, count, Comparer<int>.Create((a, b) => m[a].CompareTo(m[b])));
            double at = totalWeight * 0.98, run = 0.0;
            // the picture's middle by its cells, each alike (by the meter's weights the characters' cells are half of it: the
            // subject in the dark hid the room behind it)
            float top = m[_photoOrder[count - 1]], middle = m[_photoOrder[count / 2]];
            for (int k = 0; k < count; k++)
            {
                run += _eyeWeight[_photoOrder[k]];
                if (run >= at)
                {
                    top = m[_photoOrder[k]];
                    break;
                }
            }
            float shown = top * Mathf.Pow(2f, exposed) / Mathf.Max(range, 1e-6f) * ShownExposure;
            float over = Mathf.Log(Mathf.Max(shown, 1e-9f) / PhotoWhite, 2f);
            float held = over <= 0f ? 0f : over <= most ? over : Mathf.Lerp(most, 0f, Mathf.Clamp01(over - most));
            // 2026-12-15 (map 35, the studio's love hotel: the subject in a dark corner, 1 lx, before a room at a few hundred -
            // the picture's mean 195 of 255, nothing held: more than a stop past the range reads as 'a lamp, let it go'): half of
            // the picture within a stop of white is not a lamp. The picture's middle (its cells, each alike) at most a stop
            // under white, by at most [Photoreal] Whole-frame overexposure hold
            float frameMost = _photoFrameHold != null ? _photoFrameHold.Value : 0f;
            if (frameMost > 0f && middle > 0f)
            {
                float middleShown = middle * Mathf.Pow(2f, exposed - held) / Mathf.Max(range, 1e-6f) * ShownExposure;
                float middleOver = Mathf.Log(Mathf.Max(middleShown, 1e-9f) / (PhotoWhite * 0.5f), 2f);
                if (middleOver > 0f)
                    held += Mathf.Min(middleOver, frameMost);
            }
            return held;
        }

        // the correlated colour temperature of a linear sRGB light (McCamy's cubic from its CIE xy); 0 when unknown
        internal static float CorrelatedColourTemperature(Vector3 rgb)
        {
            float X = 0.4124f * rgb.x + 0.3576f * rgb.y + 0.1805f * rgb.z;
            float Y = 0.2126f * rgb.x + 0.7152f * rgb.y + 0.0722f * rgb.z;
            float Z = 0.0193f * rgb.x + 0.1192f * rgb.y + 0.9505f * rgb.z;
            float sum = X + Y + Z;
            if (!(sum > 1e-9f))
                return 0f;
            float x = X / sum, y = Y / sum;
            float n = (x - 0.3320f) / (0.1858f - y);
            return Mathf.Clamp(449f * n * n * n + 3525f * n * n + 6823.3f * n + 5520.33f, 1000f, 40000f);
        }

        // the share of a light's cast a camera's auto white balance takes away, by its colour temperature (see above).
        // 2026-11-12, the second check (renders/20261112_183009_photoreal_camera: the beach's sun, 5600 K, came out b* +7 with
        // nothing taken away): a camera's white is daylight's - its daylight preset and its auto balance in the sun render a
        // sunlit grey card neutral (about 5500 K: an estimate from the cameras' daylight presets, 5200 - 5500 K). So all of the
        // cast from 5500 K up (cooler light: shade, overcast, the sky through a window - estimated), the measured 0.41 at
        // 3200 K and below, between them by mired. The data's 4800 K lamps (b* +2 to +14 left) do not fit a neutral sun; the
        // sun is what a photograph of a sunlit scene shows, so it wins until photographs say otherwise
        internal static float CameraWhiteDegree(float cct)
        {
            if (cct <= 0f)
                return 0f;
            float mired = 1e6f / cct;
            const float tungsten = 1e6f / 3200f, daylight = 1e6f / 5500f;
            if (mired >= tungsten)
                return 0.41f;
            if (mired <= daylight)
                return 1f;
            return Mathf.Lerp(1f, 0.41f, (mired - daylight) / (tungsten - daylight));
        }

        // 2026-11-12: the darkest a camera can expose for (its slowest hand-held shutter, widest aperture, highest auto ISO),
        // as EV at ISO 100: [Photoreal] Darkest exposure (EV100). A scene that needs more is shown that many stops darker
        // (a phone's night mode stacks frames past this; a single exposure does not). The needed EV100 from the meter: incident
        // EV100 = log2(E lx x 100 / 250) (ISO 2720's incident constant C = 250), reflected EV100 = log2(L cd/m2 x 100 / 12.5)
        private float PhotorealDarkLimit(float neededEv100)
        {
            return Mathf.Max(0f, _photoDarkest.Value - neededEv100);
        }

        // the photoreal camera's white balance gains (eased over a second as the main line's)
        private Vector3 UpdatePhotorealWhite(bool live)
        {
            Vector3 target = Vector3.one;
            if (live)
            {
                Vector3 light = PhotorealSubjectLight(_hookedCamera);
                if (light == Vector3.zero)
                    light = EstimateLightOnCharacters(); // no character: the lights where the camera is, the room's light around
                if (light.x > 1e-7f && light.y > 1e-7f && light.z > 1e-7f)
                {
                    _photoCct = CorrelatedColourTemperature(light);
                    _photoDegree = CameraWhiteDegree(_photoCct);
                    target = WhiteGainsFor(light, _photoDegree);
                }
            }
            float rate = 1f - Mathf.Exp(-Mathf.Min(Time.unscaledDeltaTime, 0.25f) / 1.0f);
            _photoWhiteGain = Vector3.Lerp(_photoWhiteGain, target, rate);
            _photoWhiteTarget = target; // 2026-11-18: kept for BotStats only
            if (live && Time.unscaledTime >= _photoWhiteLogAt)
            {
                _photoWhiteLogAt = Time.unscaledTime + 10f;
                Logger.LogInfo("Photoreal camera: the light on the subject " + _photoCct.ToString("0") + " K (" +
                               (_photoFromProbe ? "the probe facing the camera" : "the estimate over the characters") +
                               "), the camera takes away " + (_photoDegree * 100f).ToString("0") + " % of its cast, gains " +
                               _photoWhiteGain.ToString("F3"));
            }
            return _photoWhiteGain;
        }

        // the incident-light meter: what an 18 % grey card at the nearest character, facing the camera, receives (luminance as
        // drawn: a white Lambertian surface's value before the exposure); 0 without a character
        private float PhotorealIncident(Camera camera)
        {
            Vector3 light = PhotorealSubjectLight(camera);
            return 0.2126f * light.x + 0.7152f * light.y + 0.0722f * light.z;
        }

        // the light on that card (rgb as drawn); zero without a character. 2026-11-12, the third check
        // (renders/20261112_190614_photoreal_camera: the H room by day over by 1.2 stops and b* -8, the beach under by 0.6):
        // the estimate below averaged the light around over all of the characters' texels - their backs and their hair's
        // shade with the window's light on their fronts - and turned every light by a quarter; the main line's probe measures
        // it on the side the camera sees
        private Vector3 PhotorealSubjectLight(Camera camera)
        {
            // 2026-11-13 (in the H room, the open-legged position held, the reading jumped 56 - 474 lx within
            // seconds - one point of the probe volume 15 cm before the chest, as each frame has it - and the eye never settled,
            // two runs of a shot half a stop apart): read as a camera's auto exposure reads, the median of the readings over the
            // last PhotoMeterWindow seconds since the last cut (a camera's exposure settles in about a second; the median drops
            // the probes' brief dips and spikes), one reading a frame
            if (Time.frameCount != _photoSampledFrame)
            {
                _photoSampledFrame = Time.frameCount;
                float now = Time.unscaledTime;
                float since = Mathf.Max(_eyeCutAt, Mathf.Max(_mapChangedAt, _mapArrivedAt));
                _photoSamples.RemoveAll(x => x.Key < now - PhotoMeterWindow || x.Key < since);
                Vector3 reading = PhotorealSubjectLightNow(camera);
                if (reading != Vector3.zero)
                    _photoSamples.Add(new KeyValuePair<float, Vector3>(now, reading));
                if (_photoSamples.Count == 0)
                    _photoMedian = Vector3.zero;
                else
                {
                    _photoSorted.Clear();
                    foreach (KeyValuePair<float, Vector3> x in _photoSamples)
                        _photoSorted.Add(x.Value);
                    _photoSorted.Sort((u, v) => (0.2126f * u.x + 0.7152f * u.y + 0.0722f * u.z).CompareTo(0.2126f * v.x + 0.7152f * v.y + 0.0722f * v.z));
                    _photoMedian = _photoSorted[_photoSorted.Count / 2];
                }
            }
            return _photoMedian;
        }

        private const float PhotoMeterWindow = 2f;

        // for the log: the window's readings - how many, their lowest and highest in lux
        private string PhotorealMeterNote()
        {
            if (_photoSorted.Count == 0)
                return "no readings";
            Vector3 lo = _photoSorted[0], hi = _photoSorted[_photoSorted.Count - 1];
            float l = (0.2126f * lo.x + 0.7152f * lo.y + 0.0722f * lo.z) * DrawnToLux, h = (0.2126f * hi.x + 0.7152f * hi.y + 0.0722f * hi.z) * DrawnToLux;
            return "median of " + _photoSorted.Count + " readings in " + PhotoMeterWindow.ToString("0.#") + " s, " + l.ToString("0") + " - " + h.ToString("0") + " lx";
        }
        private readonly List<KeyValuePair<float, Vector3>> _photoSamples = new List<KeyValuePair<float, Vector3>>();
        private readonly List<Vector3> _photoSorted = new List<Vector3>();
        private int _photoSampledFrame = -1;
        private Vector3 _photoMedian;

        // 2026-11-17 (the studio check, renders/20261117_042233_session: cs0005956's own camera 19 m off the people, none of them
        // in view, metered at the nearest one's chest - 1.44 million lx under a studio lamp - and came out black, -3.84 stops):
        // the incident meter reads a subject the camera sees - the first probe (nearest first) inside the view, at most this far;
        // none in view, no reading, and the meter is the reflected one (OnSceneMeter), as this file's head says
        private const float PhotoSubjectReach = 20f;
        private int _photoProbe = -1;
        private float _photoLightsLogAt = -100f;

        private int PhotorealProbeInView(Camera camera)
        {
            int n = MeterProbeCount;
            if (_photoInView != null && !_photoInView.Value)
                return n > 0 ? 0 : -1; // the switch off: the nearest, as before
            for (int i = 0; i < n; i++)
            {
                Vector3 v = camera.WorldToViewportPoint(_probeList[i].Value);
                if (v.z > camera.nearClipPlane && v.z <= PhotoSubjectReach && v.x >= -0.05f && v.x <= 1.05f && v.y >= -0.05f && v.y <= 1.05f)
                    return i;
            }
            return -1;
        }

        // 2026-11-17 (a diagnosis, not a fix - the units of light are the main line's): a reading brighter than the
        // sun's (150 000 lx) has every light listed at the probe once in 10 s: its kind, place, distance, the Unity light's
        // intensity and range, and what it gives there in lux (StrengthAt, the shaders' falloff, facing the light)
        private void LogLightsAtProbe(int probe, Vector3 measured)
        {
            float lux = (0.2126f * measured.x + 0.7152f * measured.y + 0.0722f * measured.z) * DrawnToLux;
            if (lux < 150000f || Time.unscaledTime < _photoLightsLogAt)
                return;
            _photoLightsLogAt = Time.unscaledTime + 10f;
            Vector3 at = _probeList[probe].Value;
            var text = new System.Text.StringBuilder();
            text.Append("Photoreal camera: the incident meter at probe " + probe + " (" + at.ToString("F2") + ") reads " + lux.ToString("0") +
                        " lx, brighter than the sun; the lights there:");
            float direct = 0f;
            for (int i = 0; i < _roomLightsSent && i < MaxLights; i++)
            {
                float there = StrengthAt(i, at) * DrawnToLux;
                direct += there;
                if (there < 0.01f * lux)
                    continue;
                Vector4 pos = _lightPos[i], col = _lightColor[i];
                Light unity = _slotLights[i];
                string kind = pos.w < 1.5f ? "directional" : pos.w < 2.5f ? "point" : "spot";
                float distance = pos.w < 1.5f ? 0f : Vector3.Distance(new Vector3(pos.x, pos.y, pos.z), at);
                text.Append("\n  #" + i + " " + kind + (pos.w - Mathf.Floor(pos.w) > 0.1f ? " (physical lamp)" : "") +
                            (unity != null ? " '" + unity.name + "' Unity intensity " + unity.intensity.ToString("0.###") + ", range " + unity.range.ToString("0.##") : " (a lamp of our own)") +
                            " at " + new Vector3(pos.x, pos.y, pos.z).ToString("F2") + (pos.w < 1.5f ? "" : ", " + distance.ToString("0.000") + " m from the probe") +
                            ", drawn " + new Vector3(col.x, col.y, col.z).ToString("F3") + " range " + col.w.ToString("0.##") + ": " + there.ToString("0") + " lx there");
            }
            text.Append("\n  the lights' direct sum " + direct.ToString("0") + " lx (facing each), the reading " + lux.ToString("0") + " lx");
            Logger.LogInfo(text.ToString());
        }

        // the reading now (one frame's)
        private Vector3 PhotorealSubjectLightNow(Camera camera)
        {
            _photoProbe = camera == null || _probeList.Count == 0 ? -1 : PhotorealProbeInView(camera);
            if (_photoProbe < 0)
            {
                _photoFromProbe = false;
                return Vector3.zero;
            }
            if (IncidentLightAtProbe(_photoProbe, out Vector3 measured, out _))
            {
                _photoFromProbe = true;
                LogLightsAtProbe(_photoProbe, measured);
                return measured;
            }
            _photoFromProbe = false;
            // the probe volume has no answer there yet: the estimate over the characters, each of lights 0 - 3 four times its
            // quarter by the cosine to the card, plus the light around (the mean over the characters' seen texels)
            Vector3 subject = _probeList[_photoProbe].Value;
            Vector3 toCamera = camera.transform.position - subject;
            if (toCamera.sqrMagnitude < 1e-8f)
                return Vector3.zero;
            toCamera.Normalize();
            EstimateLightOnCharacters(); // the parts as of now (_whiteParts, _whiteBounce)
            Vector3 e = Vector3.zero;
            int count = Math.Min(Math.Min(_roomLightsSent, 4), _whiteParts.Length);
            for (int i = 0; i < count; i++)
            {
                Vector3 part = _whiteParts[i];
                if (part.x + part.y + part.z <= 0f)
                    continue;
                Vector4 a = _lightPos[i];
                Vector3 toLight = a.w < 1.5f ? new Vector3(a.x, a.y, a.z) : new Vector3(a.x, a.y, a.z) - subject;
                if (toLight.sqrMagnitude < 1e-8f)
                    continue;
                e += part * (4f * Mathf.Max(0f, Vector3.Dot(toCamera, toLight.normalized)));
            }
            return e + _whiteBounce;
        }
    }
}
