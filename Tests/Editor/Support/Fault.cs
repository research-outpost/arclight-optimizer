using System;
using System.Linq;
using System.Reflection;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Makes package methods throw while it exists, without a switch in the package: through the Harmony that ships with the VRChat SDK, not
    // referenced so the tests compile without it.
    internal sealed class Fault : IDisposable
    {
        internal const string Words = "Broken on purpose.";
        private const string Id = "research-outpost.arclight.tests";
        private readonly object harmony;

        // Static, because Harmony calls static methods.
        private static Action<string> atStep;
        private static Action<object> atCall;

        private Fault(MethodBase[] methods, string before, string after)
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "0Harmony");
            Type type = assembly.GetType("HarmonyLib.Harmony", true), patch = assembly.GetType("HarmonyLib.HarmonyMethod", true);
            harmony = Activator.CreateInstance(type, Id);
            object Hook(string name) => name == null ? null : Activator.CreateInstance(patch, typeof(Fault).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static));
            var apply = type.GetMethods().Single(m => m.Name == "Patch");
            foreach (var method in methods)
            {
                var arguments = new object[apply.GetParameters().Length];
                arguments[0] = method; arguments[1] = Hook(before); arguments[2] = Hook(after);
                apply.Invoke(harmony, arguments);
            }
        }

        private static void Step(string name) => atStep?.Invoke(name);
        private static void Call(object __instance) => atCall?.Invoke(__instance); // The name is Harmony's.

        // At the start of every step a build names in its report.
        internal static Fault AtSteps(Action<string> step)
        {
            atStep = step;
            return new Fault(new MethodBase[] { typeof(Editor.TextureOptimizerPlugin).Assembly.GetType("ResearchOutpost.AvatarTextureOptimizer.Editor.BuildTimings", true).GetMethod("Start", BindingFlags.NonPublic | BindingFlags.Instance) }, null, nameof(Step));
        }

        internal static Fault AtCalls(Action<object> call, bool after, params MethodBase[] methods)
        {
            atCall = call;
            return new Fault(methods, after ? null : nameof(Call), after ? nameof(Call) : null);
        }

        public void Dispose()
        {
            atStep = null; atCall = null;
            harmony.GetType().GetMethod("UnpatchAll", new[] { typeof(string) }).Invoke(harmony, new object[] { Id });
        }
    }
}
