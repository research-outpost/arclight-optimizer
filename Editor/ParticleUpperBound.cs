using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Lowers Max Particles to the most a system can ever have alive, so nothing on screen changes. Bound: (highest rate over time) x (longest start
    // lifetime + one frame) plus every burst that can fire within one lifetime, rounded up per source; for a non-looping system also everything it
    // ever emits. A trail that may outlive its particle keeps it counted until the trail is gone. Curve maxima are exact (cubic segments solved),
    // tangent overshoot included.
    // Left alone: emission over distance (depends on movement), ring-buffer mode (particles outlive their lifetime), lifetime by emitter speed,
    // sub-emitter targets (other systems emit into them), weighted curve keys, and any system an animation changes outside LookOnlyModules (those
    // cannot change how many are emitted or how long they live).
    internal sealed class ParticleUpperBound : Pass
    {
        // The longest step in one frame is Time.maximumDeltaTime (1/3 s by default); the margin is headroom over that for a slower-than-default one.
        internal const float FrameMargin = .5f;

        // Also removes systems that can never emit (they still cost an update every frame), unless another component references them or their
        // playback starts particle systems below them; and turns off modules that provably do nothing: per-particle trails with lifetime always 0,
        // collision that can hit nothing (World mode with no layers, Planes mode with no planes).
        internal override void Run(Edit edit)
        {
            var analysis = edit.Avatar;
            int lowered = 0, removed = 0, trailsOff = 0, collisionsOff = 0;
            var systems = analysis.Root.GetComponentsInChildren<ParticleSystem>(true);
            long before = systems.Sum(s => (long)s.main.maxParticles), after = before;
            var subEmitterTargets = new HashSet<ParticleSystem>();
            foreach (var system in systems)
            {
                var sub = system.subEmitters;
                for (int i = 0; i < sub.subEmittersCount; i++)
                    if (sub.GetSubEmitterSystem(i)) subEmitterTargets.Add(sub.GetSubEmitterSystem(i));
            }
            foreach (var system in systems)
            {
                var renderer = system.GetComponent<ParticleSystemRenderer>();
                // Renderer animation (typically material curves) does not stand the pass down: it cannot change particle counts.
                if (subEmitterTargets.Contains(system) || analysis.IsAnimated(system, property => !LookOnly(property)) || Exclusions.Excluded(system)) continue;
                long bound = Bound(system);
                var main = system.main;
                // A Stop Action (Disable, Destroy, Callback) still acts at the system's end, even with nothing emitted.
                if (bound == 0 && main.stopAction == ParticleSystemStopAction.None && !analysis.ReferencesTo(system).Any(c => c != renderer) && !analysis.ReferencesTo(renderer).Any(c => c != system) &&
                    system.GetComponentsInChildren<ParticleSystem>(true).Length == 1)
                {
                    removed++;
                    after -= main.maxParticles;
                    if (renderer) edit.Remove(renderer);
                    edit.Remove(system);
                    continue;
                }
                if (TrailsInert(system)) { edit.Change(system, () => { var trails = system.trails; trails.enabled = false; }); trailsOff++; }
                if (CollisionInert(system)) { edit.Change(system, () => { var collision = system.collision; collision.enabled = false; }); collisionsOff++; }
                if (bound < 0 || bound >= main.maxParticles) continue;
                lowered++;
                after -= main.maxParticles - bound;
                edit.Change(system, () => main.maxParticles = (int)bound);
            }
            if (lowered + removed + trailsOff + collisionsOff > 0)
                edit.Say("Particles: total Max Particles " + before + " -> " + after + " (" +
                    (OptimizationLog.Count(lowered, "system lowered to its reachable peak", "systems lowered to their reachable peak") +
                     OptimizationLog.Count(removed, "system that can never emit removed", "systems that can never emit removed") +
                     OptimizationLog.Count(trailsOff, "zero-lifetime trail module off", "zero-lifetime trail modules off") +
                     OptimizationLog.Count(collisionsOff, "collision module that can hit nothing off", "collision modules that can hit nothing off")).TrimEnd(',', ' ') + ").");
        }

        // Serialized modules that never add, remove or re-time particles, only shape birth place, motion, turn, size, tint and light. What this pass
        // reads or changes lives elsewhere ("InitialModule" with lifetime and Max Particles, emission, lifetime by emitter speed, collision,
        // triggers, which can kill particles, sub-emitters, trails, the system's duration, looping, speed and stop action): a curve on any property
        // not listed stands the pass down (fail closed, by name).
        private static readonly string[] LookOnlyModules =
        {
            "ShapeModule.", "VelocityModule.", "InheritVelocityModule.", "ForceModule.", "ExternalForcesModule.", "ClampVelocityModule.", "NoiseModule.",
            "SizeModule.", "SizeBySpeedModule.", "RotationModule.", "RotationBySpeedModule.", "ColorModule.", "ColorBySpeedModule.", "UVModule.",
            "LightsModule.", "CustomDataModule."
        };

        internal static bool LookOnly(string property) =>
            !string.IsNullOrEmpty(property) && LookOnlyModules.Any(module => property.StartsWith(module, StringComparison.Ordinal));

        internal static bool TrailsInert(ParticleSystem system)
        {
            var trails = system.trails;
            return trails.enabled && trails.mode == ParticleSystemTrailMode.PerParticle && Max(trails.lifetime, out float max) && max <= 0;
        }

        internal static bool CollisionInert(ParticleSystem system)
        {
            var collision = system.collision;
            if (!collision.enabled) return false;
            if (collision.type == ParticleSystemCollisionType.World) return collision.collidesWith.value == 0;
            for (int i = 0; i < collision.planeCount; i++) if (collision.GetPlane(i)) return false;
            return true;
        }

        // The most particles it can have alive; -1: cannot be bounded.
        internal static long Bound(ParticleSystem system)
        {
            var main = system.main;
            var emission = system.emission;
            if (main.ringBufferMode != ParticleSystemRingBufferMode.Disabled || system.lifetimeByEmitterSpeed.enabled) return -1;
            if (!emission.enabled) return 0;
            if (!Max(emission.rateOverDistance, out float distanceRate) || distanceRate > 0) return -1;
            if (!Max(emission.rateOverTime, out float rate) || !Max(main.startLifetime, out float lifetime)) return -1;
            rate = Math.Max(0, rate);
            lifetime = Math.Max(0, lifetime);
            // Trails that do not die with their particle keep it counted until they run out: their lifetime is a share of the particle's. A share
            // that follows a curve or the particle's size counts as endless, leaving only what the system can ever emit as a bound.
            var trails = system.trails;
            if (trails.enabled && trails.mode == ParticleSystemTrailMode.PerParticle && !trails.dieWithParticles && !TrailsInert(system))
            {
                bool known = !trails.sizeAffectsLifetime && (trails.lifetime.mode == ParticleSystemCurveMode.Constant || trails.lifetime.mode == ParticleSystemCurveMode.TwoConstants);
                lifetime = known && Max(trails.lifetime, out float share) ? lifetime * (1 + share) : float.PositiveInfinity;
            }
            float duration = Math.Max(main.duration, 1e-4f);
            // One step advances up to FrameMargin times the simulation speed.
            float window = lifetime + FrameMargin * Math.Max(1f, main.simulationSpeed);

            // Doubles: a lifetime of infinity (particles that never die) is allowed, and a long would wrap around.
            double fromRate = rate > 0 ? Math.Ceiling((double)rate * window) + 1 : 0;
            double fromBursts = 0, everBursts = 0;
            for (int i = 0; i < emission.burstCount; i++)
            {
                var burst = emission.GetBurst(i);
                if (!Max(burst.count, out float count)) return -1;
                double size = Math.Ceiling(Math.Max(0, count));
                if (size == 0 || burst.time > duration) continue;
                double interval = Math.Max(burst.repeatInterval, 1e-4f);
                double perLoop = Math.Floor((duration - burst.time) / interval) + 1;
                if (burst.cycleCount > 0) perLoop = Math.Min(perLoop, burst.cycleCount);
                double perWindow = Math.Min(perLoop, Math.Floor(window / interval) + 1);
                double loops = main.loop ? Math.Ceiling(window / duration) + 1 : 1;
                fromBursts += size * Math.Min(perLoop * loops, perWindow * loops);
                everBursts += size * perLoop;
            }
            double bound = fromRate + fromBursts;
            if (!main.loop) bound = Math.Min(bound, (rate > 0 ? Math.Ceiling((double)rate * duration) + 1 : 0) + everBursts);
            return bound < int.MaxValue ? (long)bound : -1;
        }

        internal static bool Max(ParticleSystem.MinMaxCurve curve, out float max)
        {
            max = 0;
            switch (curve.mode)
            {
                case ParticleSystemCurveMode.Constant: max = curve.constant; return true;
                case ParticleSystemCurveMode.TwoConstants: max = Math.Max(curve.constantMin, curve.constantMax); return true;
                case ParticleSystemCurveMode.Curve:
                    return Scaled(curve.curve, curve.curveMultiplier, out max);
                case ParticleSystemCurveMode.TwoCurves:
                    if (!Scaled(curve.curveMin, curve.curveMultiplier, out float a) || !Scaled(curve.curveMax, curve.curveMultiplier, out float b)) return false;
                    max = Math.Max(a, b);
                    return true;
            }
            return false;
        }

        private static bool Scaled(AnimationCurve curve, float multiplier, out float max)
        {
            max = 0;
            if (curve == null || !Range(curve, out float low, out float high)) return false;
            max = Math.Max(low * multiplier, high * multiplier);
            return true;
        }

        // Lowest and highest value over the keys, wrapped or clamped (wrapping repeats the same values).
        internal static bool Range(AnimationCurve curve, out float low, out float high)
        {
            var keys = curve.keys;
            low = high = 0;
            if (keys.Length == 0) return true;
            low = high = keys[0].value;
            foreach (var key in keys)
            {
                if (key.weightedMode != WeightedMode.None) return false;
                low = Math.Min(low, key.value); high = Math.Max(high, key.value);
            }
            for (int i = 0; i + 1 < keys.Length; i++)
            {
                Keyframe a = keys[i], b = keys[i + 1];
                double dt = b.time - a.time;
                if (dt <= 0 || float.IsInfinity(a.outTangent) || float.IsInfinity(b.inTangent)) continue; // A step holds the key values.
                // Cubic Hermite p(s) = c3 s^3 + c2 s^2 + c1 s + c0 over s in [0, 1].
                double m0 = a.outTangent * dt, m1 = b.inTangent * dt;
                double c3 = 2 * a.value + m0 - 2 * b.value + m1, c2 = -3 * a.value - 2 * m0 + 3 * b.value - m1, c1 = m0, c0 = a.value;
                foreach (double s in Roots(3 * c3, 2 * c2, c1))
                    if (s > 0 && s < 1)
                    {
                        float v = (float)(((c3 * s + c2) * s + c1) * s + c0);
                        low = Math.Min(low, v); high = Math.Max(high, v);
                    }
            }
            // Unity's float evaluation can differ from the double solution in the last bits.
            float margin = 1e-4f * Math.Max(1, Math.Max(Math.Abs(low), Math.Abs(high)));
            low -= margin; high += margin;
            return true;
        }

        private static IEnumerable<double> Roots(double a, double b, double c)
        {
            if (Math.Abs(a) < 1e-12)
            {
                if (Math.Abs(b) > 1e-12) yield return -c / b;
                yield break;
            }
            double d = b * b - 4 * a * c;
            if (d < 0) yield break;
            double r = Math.Sqrt(d);
            yield return (-b + r) / (2 * a);
            yield return (-b - r) / (2 * a);
        }
    }
}
