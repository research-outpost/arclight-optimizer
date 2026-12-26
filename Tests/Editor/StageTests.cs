using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // The rules every pass relies on, without an avatar: when a pass runs, what is left when something throws, what is said about it.
    [Category("Fast")]
    internal sealed class StageTests
    {
        private sealed class Step : Pass
        {
            private readonly string name; private readonly Needs needs; private readonly Action<Edit> run;
            internal Step(string name, Action<Edit> run, Needs needs = Needs.Nothing) { this.name = name; this.run = run; this.needs = needs; }
            internal override string Name => name;
            internal override Needs Needs => needs;
            internal override void Run(Edit edit) => run(edit);
        }

        private readonly List<string> log = new List<string>();
        private int reads;
        private int value;

        [SetUp] public void SetUp() { log.Clear(); reads = 0; value = 0; }

        // Unreadable animation (Complete is false), without a scene.
        private AvatarAnalysis Read()
        {
            reads++;
            var avatar = (AvatarAnalysis)FormatterServices.GetUninitializedObject(typeof(AvatarAnalysis));
            typeof(AvatarAnalysis).GetField(nameof(AvatarAnalysis.Bindings)).SetValue(avatar, new List<AvatarAnalysis.Binding>());
            return avatar;
        }

        private Stage New() => new Stage(new Settings { Meshes = true }, Read)
        {
            Log = e => log.Add("exception " + e.Message),
            Finished = (pass, edit) => log.Add("finished " + pass.Name + string.Concat(edit.Lines.Select(l => " " + l.Line))),
            Failed = (pass, e) => log.Add("failed " + pass.Name + " " + e.Message),
        };

        private void Add(Edit edit, int by) => edit.Do(null, () => value += by, () => value -= by);

        [Test]
        public void NothingHappensBeforeRunReturns() 
        {
            int during = -1;
            New().Run(new[] { new Step("a", e => { Add(e, 1); during = value; }) });
            Assert.That((during, value), Is.EqualTo((0, 1)));
        }

        [Test]
        public void TheSameNameRunsAgainOnlyAfterAChange()
        {
            int a = 0;
            var stage = New();
            stage.Run(new[] { new Step("a", e => a++), new Step("a", e => a++), new Step("b", e => Add(e, 1)), new Step("a", e => a++), new Step("a", e => a++) });
            Assert.That(a, Is.EqualTo(2));
        }

        [Test]
        public void APassThatChangedSomethingRunsAgainOnItsOwnResult()
        {
            int runs = 0;
            New().Run(Enumerable.Repeat(new Step("a", e => { if (runs++ == 0) Add(e, 1); }), 4));
            Assert.That(runs, Is.EqualTo(2));
        }

        [Test]
        public void TheModelIsReadAgainOnlyAfterAChange()
        {
            var stage = New();
            stage.Run(new[] { new Step("a", e => _ = e.Avatar), new Step("b", e => _ = e.Avatar), new Step("c", e => Add(e, 1)), new Step("d", e => _ = e.Avatar) });
            Assert.That(reads, Is.EqualTo(2));
        }

        [Test]
        public void AFailingReadIsBlamedOnThePassThatNeedsIt()
        {
            BuildTimings.Current = new BuildTimings();
            try
            {
                BuildTimings.Step("before");
                var stage = new Stage(new Settings { Meshes = true }, () => throw new Exception("read"));
                Assert.Throws<Exception>(() => stage.Run(new[] { new Step("a", e => { }, Needs.Animation) }));
                Assert.That(BuildTimings.Running, Is.EqualTo("a"));
            }
            finally { BuildTimings.Current = null; }
        }

        [Test]
        public void EveryListReadsTheAvatarAgain()
        {
            var stage = New();
            int runs = 0;
            for (int list = 0; list < 2; list++) stage.Run(new[] { new Step("a", e => { runs++; _ = e.Avatar; }) });
            Assert.That((runs, reads), Is.EqualTo((2, 2)));
        }

        [Test]
        public void APassStandsDownWithoutWhatItNeeds()
        {
            New().Run(new[] { new Step("animation", e => log.Add("ran"), Needs.Animation), new Step("meshes", e => log.Add("ran"), Needs.FinalMeshes) });
            Assert.That(log, Is.Empty);
        }

        [Test]
        public void AFailingPassIsTakenBackAndEndsTheList()
        {
            New().Run(new[]
            {
                new Step("a", e => { Add(e, 1); Add(e, 10); e.Do(null, () => { value += 100; throw new Exception("x"); }, () => value -= 100); e.Say("never"); }),
                new Step("b", e => { Add(e, 1000); e.Say("said"); }),
            });
            Assert.That(value, Is.Zero);
            Assert.That(log, Is.EqualTo(new[] { "exception x", "failed a x" }));
        }

        [Test]
        public void AnUndoThatFailsDoesNotStopTheOthers()
        {
            New().Run(new[]
            {
                new Step("a", e => { Add(e, 1); e.Do(null, () => { }, () => throw new Exception("stuck")); Add(e, 10); e.Do(null, () => throw new Exception("x"), () => { }); }),
                new Step("b", e => Add(e, 1000)),
            });
            Assert.That(value, Is.Zero);
            Assert.That(log, Is.EqualTo(new[] { "exception stuck", "exception x", "failed a x" }));
        }

        [Test]
        public void ADirectPassThatFailsEndsTheList()
        {
            New().Run(new Pass[] { new Direct("a", e => { value = 1; throw new Exception("x"); }, Needs.Nothing), new Step("b", e => Add(e, 1000)) });
            Assert.That(value, Is.EqualTo(1));
            Assert.That(log, Is.EqualTo(new[] { "exception x", "failed a x" }));
        }

        [Test]
        public void ADirectPassSaysWhetherItChangedAnything()
        {
            New().Run(new Pass[] { new Step("read", e => _ = e.Avatar), new Direct("a", e => false, Needs.Nothing), new Step("read 2", e => _ = e.Avatar), new Direct("b", e => true, Needs.Nothing), new Step("read 3", e => _ = e.Avatar) });
            Assert.That(reads, Is.EqualTo(2));
        }

        [Test]
        public void WhatADirectPassReplacedIsRecorded()
        {
            var stage = New();
            stage.Keep = (original, by) => log.Add("kept");
            stage.Run(new Pass[] { new Direct("a", e => { e.Replaced(null, null); return true; }, Needs.Nothing) });
            Assert.That(log, Is.EqualTo(new[] { "kept", "finished a" }));
        }

        [Test]
        public void AFigureIsTakenWhenTheChangeIsDone()
        {
            New().Run(new[] { new Step("a", e => { Add(e, 1); e.Then(() => e.Say("value " + value)); e.Then(() => throw new Exception("figure")); }) });
            Assert.That(log, Is.EqualTo(new[] { "exception figure", "finished a value 1" }));
        }

        // Cut before every change of an edit: what is left is the avatar as it was, or after the last one all of it.
        [TestCase(1), TestCase(2), TestCase(3), TestCase(4)]
        public void ACutAnywhereLeavesAllOrNothing(int cut)
        {
            var stage = New();
            int at = 0;
            stage.Reached = point => { if (++at == cut) throw new Exception(point); };
            stage.Run(new[] { new Step("a", e => { Add(e, 1); Add(e, 10); Add(e, 100); }) });
            Assert.That(value, Is.EqualTo(cut <= 3 ? 0 : 111));
            Assert.That(log.Last(), Is.EqualTo(cut <= 3 ? "failed a change" : "finished a"));
        }

        [Test]
        public void AFailingCommitEndsTheList()
        {
            var none = new List<AnimationRewriter.Clip>();
            var stage = New();
            stage.Clips = new AnimationRewriter(use => { use(none, new List<AnimationRewriter.Mask>()); throw new Exception("commit"); });
            stage.Run(new[] { new Step("a", e => { Add(e, 1); e.MovePaths((owner, path) => path); }), new Step("b", e => Add(e, 1000)) });
            Assert.That(value, Is.EqualTo(1));
            Assert.That(log.Last(), Is.EqualTo("failed a commit"));
        }

        [Test]
        public void AChangeThatFailsWhileClipsAreOpenIsTakenBackBeforeTheyClose()
        {
            int closing = -1;
            var stage = New();
            stage.Clips = new AnimationRewriter(use => { try { use(new List<AnimationRewriter.Clip>(), new List<AnimationRewriter.Mask>()); } finally { closing = value; } });
            stage.Run(new[] { new Step("a", e => { Add(e, 1); e.Do(null, () => throw new Exception("x"), () => { }); e.MovePaths((owner, path) => path); }) });
            Assert.That((closing, value), Is.EqualTo((0, 0)));
            Assert.That(log.Last(), Is.EqualTo("failed a x"));
        }

        [Test]
        public void TheJournalNotesTheUndoBeforeTheChange()
        {
            var journal = new Journal();
            var order = new List<string>();
            journal.Do(() => order.Add("do 1"), () => order.Add("undo 1"));
            Assert.Throws<Exception>(() => journal.Do(() => throw new Exception(), () => order.Add("undo 2")));
            Assert.That(journal.TakeBack(), Is.Empty);
            Assert.That(order, Is.EqualTo(new[] { "do 1", "undo 2", "undo 1" }));
        }
    }
}
