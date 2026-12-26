using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Parameter names known apps read over OSC (from their code and guides). A contact receiver or PhysBone that sends one stays even when nothing on
    // the avatar reads it and Keep Parameters for OSC Apps is off. Case does not count: a name too many costs one component, a name lost silences the
    // app.
    internal static class OscApps
    {
        private static readonly (string App, string Name)[] Names =
        {
            ("OscGoesBrrr", "OGB/.*"),            // VRCFury writes Socket, Plug, Touch; Orf and Pen in older versions.
            ("OscGoesBrrr", "VFH/Zone/.*"),
            ("OscGoesBrrr", "TPS_Internal/.*"),   // From Poiyomi's penetration setup.
            ("bHaptics", "bOSC.*"),               // bOSC/v2/..., bOSC/v2m/..., bOSC_v1...
            ("bHaptics", "bHapticsOSC.*"),
            ("ShockOSC (OpenShock)", "ShockOsc/.*"),
            ("VRCOSC (PiShock)", "VRCOSC/.*"),
            ("Patstrap", "pat_(left|right)"),
            ("Giggletech", "proximity_[0-9]+"),
            ("OSCLeash", "Leash(_(North|South|East|West))?(_[XYZ][+-])?"), // The PhysBone, with the side to turn to, and the six receivers around it.
            ("OWO Pro", "owo_pro/.*"),
            ("Shockwave suit", "Shockwave_[0-9]+"),
            ("VRC Haptics, Everything IMU", "Haptics/.*"),
            ("Haptic Pancake", "Haptic(Head|Chest|Hips|(Elbow|Knee|Foot)(Left|Right))"),
            ("DakyHapticsOSC", "haptX-.*"),
            ("PatMe", "PatMe/.*"),
            ("VrcLovenseConnect", "LovenseHaptics"),
            ("ShockVRC (PiShock)", "pishock/Touchpoint_.*"),
            ("ShockyOSC", "Shocky/Shock/.*"),
            ("DG-LAB apps", "DG-LAB/.*"),
            ("DG-LAB apps", "Shock/(TouchArea[A-C]|wildcard/.*)"),
            ("DG-LAB apps", "(pcs|lms)/.*"),      // Contact systems those apps listen to.
            ("DG-LAB apps", "lms-penis-proximity[AB].*"),
            ("osc-toys", "Ear[LR]Dis"),
        };

        private static readonly Regex Known = new Regex(@"\A(" + string.Join("|", Names.Select(n => n.Name)) + @")\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

        internal static bool Reads(string parameter) => Known.IsMatch(parameter);
    }
}
