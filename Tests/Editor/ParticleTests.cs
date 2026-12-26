using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class ParticleTests : AvatarTests
    {
        private static ParticleSystem System(TestAvatar avatar, float rate)
        {
            var system = avatar.Bone("Sparks", avatar.Head, Vector3.zero).gameObject.AddComponent<ParticleSystem>();
            var emission = system.emission;
            emission.rateOverTime = rate;
            return system;
        }

        // Ten particles per burst, bursts half a second apart, 5 seconds long. Infinite lifetime keeps particles for good: a loop of it has no peak.
        [TestCase(float.PositiveInfinity, true, 1, 0, ExpectedResult = -1)]
        [TestCase(float.PositiveInfinity, true, 1, 3, ExpectedResult = -1)]
        [TestCase(float.PositiveInfinity, false, 1, 0, ExpectedResult = 10)]
        [TestCase(float.PositiveInfinity, false, 5, 0, ExpectedResult = 50)]
        [TestCase(float.PositiveInfinity, false, 5, 2, ExpectedResult = 61)]
        [TestCase(1, true, 1, 2, ExpectedResult = 24)]
        [TestCase(1, false, 5, 0, ExpectedResult = 40)]
        public long TheMostParticlesAliveAtOnce(float lifetime, bool loop, int cycles, float rate)
        {
            var system = System(NewAvatar(), rate);
            var main = system.main;
            main.startLifetime = lifetime; main.loop = loop;
            var emission = system.emission;
            emission.SetBursts(new[] { new ParticleSystem.Burst(0, 10, 10, cycles, .5f) });
            return ParticleUpperBound.Bound(system);
        }

        // A particle whose trail may outlive it counts until the trail is gone.
        [TestCase(true, false, false, ExpectedResult = 26)]
        [TestCase(false, false, false, ExpectedResult = 46)]
        [TestCase(false, true, false, ExpectedResult = -1)]
        [TestCase(false, false, true, ExpectedResult = -1)]
        public long ATrailKeepsItsParticleCounted(bool dies, bool curve, bool bySize)
        {
            var system = System(NewAvatar(), 10);
            system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var main = system.main;
            main.startLifetime = 2;
            var trails = system.trails;
            trails.enabled = true; trails.dieWithParticles = dies; trails.sizeAffectsLifetime = bySize;
            trails.lifetime = curve ? new ParticleSystem.MinMaxCurve(1, AnimationCurve.Linear(0, 0, 1, 1)) : new ParticleSystem.MinMaxCurve(.9f, 1);
            long bound = ParticleUpperBound.Bound(system);
            int peak = 0;
            for (int step = 0; step < 600; step++)
            {
                system.Simulate(1 / 60f, false, step == 0, false);
                peak = Mathf.Max(peak, system.particleCount);
            }
            Assert.Greater(peak, 0);
            if (bound >= 0) Assert.LessOrEqual(peak, bound);
            return bound;
        }

        [Test]
        public void TheObjectOfASystemThatNeverEmitsGoes()
        {
            var avatar = NewAvatar();
            avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, .9f, 0)), avatar.Hips, avatar.Material("Skin", null, Color.gray));
            var system = System(avatar, 0);
            var emission = system.emission;
            emission.enabled = false;
            var built = Same(avatar);
            Assert.IsNull(built.Find("Sparks"));
            built.Says("1 system that can never emit removed");
        }

        // One system is lowered; one stays because its emission depends on how it moves.
        [Test]
        public void TheTotalCountsTheSystemsThatStay()
        {
            var avatar = NewAvatar();
            var lowered = System(avatar, 10);
            var emission = System(avatar, 10).emission;
            emission.rateOverDistance = 1;
            Build(avatar).Says("total Max Particles 2000 -> " + (1000 + ParticleUpperBound.Bound(lowered)) + " (1 system lowered");
        }
    }
}
