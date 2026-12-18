using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace NX10Legacy.Tests
{
    public class TouchKinematicsTrackerTests
    {
        private string _tempDir;
        private string _baselinePath;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "nx10_touch_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _baselinePath = Path.Combine(_tempDir, "touch_baseline.json");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }

        [Test]
        public void CompletedGestures_ExplicitUpAndPollDrop_UpdateTouchEma10sWithExactDecay()
        {
            var tracker = new NX10TouchKinematicsTracker(_baselinePath);
            var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

            // Gesture 1: explicit down at t=0.0s, up at t=0.2s
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("1", "down", 3.0) }, t0);
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("1", "up", 3.0) }, t0.AddMilliseconds(200));

            // Immediately after gesture 1 ends: touch_ema_10s == 1.0
            NX10TouchKinematicsSnapshot snap1 = tracker.GetSnapshot(t0.AddMilliseconds(200));
            Assert.AreEqual(1.0f, snap1.TouchEma10s, 1e-4f);

            // Gesture 2: down at t=10.0s, then disappears on next poll at t=10.2s (no explicit "up")
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("2", "down", 3.5) }, t0.AddSeconds(10.0));
            tracker.ProcessTouchPoll(Array.Empty<NX10TouchSampleInput>(), t0.AddSeconds(10.2));

            // At t=10.2s: gesture 1 decayed by exp(-10.0/10.0) = 0.367879, plus 1.0 from gesture 2 = 1.367879
            NX10TouchKinematicsSnapshot snap2 = tracker.GetSnapshot(t0.AddSeconds(10.2));
            Assert.AreEqual(1.367879f, snap2.TouchEma10s, 1e-4f);

            // 10s later with no touches (t=20.2s): 1.367879 * exp(-1.0) = 0.503215
            NX10TouchKinematicsSnapshot snap3 = tracker.GetSnapshot(t0.AddSeconds(20.2));
            Assert.AreEqual(0.503215f, snap3.TouchEma10s, 1e-4f);
        }

        [Test]
        public void BaselineLocksAt180Seconds_ComputesExactZScores_ClipsExtremes_AndExpiresStaleEma()
        {
            var tracker = new NX10TouchKinematicsTracker(_baselinePath);
            var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

            // Seed 5 baseline gestures during Day-0 play:
            // durations = [100, 200, 300, 400, 500] ms -> mean=300, sd=158.113883
            // radii     = [2, 3, 4, 5, 6] mm           -> mean=4,   sd=1.58113883
            double[] durs = { 100.0, 200.0, 300.0, 400.0, 500.0 };
            double[] rads = { 2.0, 3.0, 4.0, 5.0, 6.0 };
            for (int i = 0; i < durs.Length; i++)
            {
                DateTime start = t0.AddSeconds(i * 10);
                tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"g{i}", "down", rads[i]) }, start);
                tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"g{i}", "up", rads[i]) }, start.AddMilliseconds(durs[i]));
            }

            tracker.AdvanceActiveTime(179.0);
            Assert.IsFalse(tracker.IsBaselineLocked);
            NX10TouchKinematicsSnapshot preLock = tracker.GetSnapshot(t0.AddSeconds(179.0));
            Assert.AreEqual(0f, preLock.HasZDurEma15s);
            Assert.AreEqual(0f, preLock.ZDurEma15s);
            Assert.AreEqual(0f, preLock.HasZRadEma15s);
            Assert.AreEqual(0f, preLock.ZRadEma15s);

            // Lock baseline at 180s and start a fresh session (resets EMAs, keeps frozen baseline)
            tracker.AdvanceActiveTime(1.0);
            Assert.IsTrue(tracker.IsBaselineLocked);
            tracker.ResetSessionState();

            // Subsequent gestures after lock must NOT drift the frozen baseline
            DateTime s2 = t0.AddSeconds(500.0);
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("a", "down", 2.0) }, s2);
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("a", "up", 2.0) }, s2.AddMilliseconds(100.0));

            NX10TouchKinematicsSnapshot snapA = tracker.GetSnapshot(s2.AddMilliseconds(100.0));
            Assert.AreEqual(1f, snapA.HasZDurEma15s);
            Assert.AreEqual(-1.264911f, snapA.ZDurEma15s, 1e-4f);
            Assert.AreEqual(1f, snapA.HasZRadEma15s);
            Assert.AreEqual(-1.264911f, snapA.ZRadEma15s, 1e-4f);

            // 15s later: second gesture dur=500ms, rad=6mm -> weighted EMA z = +0.584537
            DateTime s3 = s2.AddMilliseconds(100.0).AddSeconds(15.0);
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("b", "down", 6.0) }, s3.AddMilliseconds(-500.0));
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("b", "up", 6.0) }, s3);

            NX10TouchKinematicsSnapshot snapB = tracker.GetSnapshot(s3);
            Assert.AreEqual(0.584537f, snapB.ZDurEma15s, 1e-4f);
            Assert.AreEqual(0.584537f, snapB.ZRadEma15s, 1e-4f);

            // Stale EMA (>180s since last touch) becomes inactive (0f)
            NX10TouchKinematicsSnapshot stale = tracker.GetSnapshot(s3.AddSeconds(181.0));
            Assert.AreEqual(0f, stale.HasZDurEma15s);
            Assert.AreEqual(0f, stale.ZDurEma15s);
            Assert.AreEqual(0f, stale.HasZRadEma15s);
            Assert.AreEqual(0f, stale.ZRadEma15s);

            // Extreme gesture clips z-score cleanly at +6.0
            tracker.ResetSessionState();
            DateTime s4 = s3.AddSeconds(300.0);
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("c", "down", 30.0) }, s4);
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("c", "up", 30.0) }, s4.AddMilliseconds(5000.0));
            NX10TouchKinematicsSnapshot extreme = tracker.GetSnapshot(s4.AddMilliseconds(5000.0));
            Assert.AreEqual(6.0f, extreme.ZDurEma15s, 1e-4f);
            Assert.AreEqual(6.0f, extreme.ZRadEma15s, 1e-4f);
        }

        [Test]
        public void BaselinePersistsAcrossRestarts_BothPartialProgressAndLockedState()
        {
            var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

            // Session 1: 100s of play with 3 gestures, then app pauses/quits
            var tracker1 = new NX10TouchKinematicsTracker(_baselinePath);
            double[] durs1 = { 100.0, 200.0, 300.0 };
            double[] rads1 = { 2.0, 3.0, 4.0 };
            for (int i = 0; i < durs1.Length; i++)
            {
                DateTime st = t0.AddSeconds(i * 10);
                tracker1.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"s1_{i}", "down", rads1[i]) }, st);
                tracker1.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"s1_{i}", "up", rads1[i]) }, st.AddMilliseconds(durs1[i]));
            }
            tracker1.AdvanceActiveTime(100.0);
            tracker1.SaveBaseline();
            Assert.IsFalse(tracker1.IsBaselineLocked);

            // Session 2 (fresh instance reloading from disk): 80s more with 2 gestures -> reaches 180s and auto-saves locked baseline
            var tracker2 = new NX10TouchKinematicsTracker(_baselinePath);
            Assert.IsFalse(tracker2.IsBaselineLocked);
            Assert.AreEqual(100.0, tracker2.CumulativeActiveSeconds, 1e-3);

            double[] durs2 = { 400.0, 500.0 };
            double[] rads2 = { 5.0, 6.0 };
            for (int i = 0; i < durs2.Length; i++)
            {
                DateTime st = t0.AddSeconds(200 + i * 10);
                tracker2.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"s2_{i}", "down", rads2[i]) }, st);
                tracker2.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"s2_{i}", "up", rads2[i]) }, st.AddMilliseconds(durs2[i]));
            }
            tracker2.AdvanceActiveTime(80.0);
            Assert.IsTrue(tracker2.IsBaselineLocked);

            // Session 3 (fresh instance reloading locked baseline): produces exact z-score from combined [100..500] / [2..6] baseline
            var tracker3 = new NX10TouchKinematicsTracker(_baselinePath);
            Assert.IsTrue(tracker3.IsBaselineLocked);

            DateTime s3 = t0.AddSeconds(1000);
            tracker3.ProcessTouchPoll(new[] { new NX10TouchSampleInput("s3", "down", 2.0) }, s3);
            tracker3.ProcessTouchPoll(new[] { new NX10TouchSampleInput("s3", "up", 2.0) }, s3.AddMilliseconds(100.0));

            NX10TouchKinematicsSnapshot snap = tracker3.GetSnapshot(s3.AddMilliseconds(100.0));
            Assert.AreEqual(1f, snap.HasZDurEma15s);
            Assert.AreEqual(-1.264911f, snap.ZDurEma15s, 1e-4f);
            Assert.AreEqual(1f, snap.HasZRadEma15s);
            Assert.AreEqual(-1.264911f, snap.ZRadEma15s, 1e-4f);
        }

        [Test]
        public void StaticOrZeroRadiusDevice_DisablesRadiusZScore_WhileKeepingDurationZScoreActive()
        {
            // Corrupt file should also be ignored safely without throwing
            File.WriteAllText(_baselinePath, "{corrupt json");
            var tracker = new NX10TouchKinematicsTracker(_baselinePath);
            var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

            // Budget Android: varied tap durations, but constant radius = 1.0mm
            double[] durs = { 100.0, 200.0, 300.0, 400.0, 500.0 };
            for (int i = 0; i < durs.Length; i++)
            {
                DateTime st = t0.AddSeconds(i * 10);
                tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"a{i}", "down", 1.0) }, st);
                tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"a{i}", "up", 1.0) }, st.AddMilliseconds(durs[i]));
            }
            tracker.AdvanceActiveTime(180.0);
            tracker.ResetSessionState();

            DateTime s2 = t0.AddSeconds(400);
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("x", "down", 1.0) }, s2);
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("x", "up", 1.0) }, s2.AddMilliseconds(100.0));

            NX10TouchKinematicsSnapshot snap = tracker.GetSnapshot(s2.AddMilliseconds(100.0));
            Assert.AreEqual(1f, snap.HasZDurEma15s);
            Assert.AreEqual(-1.264911f, snap.ZDurEma15s, 1e-4f);
            Assert.AreEqual(0f, snap.HasZRadEma15s);
            Assert.AreEqual(0f, snap.ZRadEma15s);
        }

        [Test]
        public void ClearActiveGesturesOnPause_PreventsPhantomDurationSpikeOnResume()
        {
            var tracker = new NX10TouchKinematicsTracker(_baselinePath);
            var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

            // Finger is down when app pauses
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("p1", "down", 3.0) }, t0);
            Assert.IsTrue(tracker.HasActiveTouches);

            tracker.ClearActiveGestures();
            Assert.IsFalse(tracker.HasActiveTouches);

            // App resumes 60s later with no touches active -> must NOT inject a phantom gesture
            tracker.ProcessTouchPoll(Array.Empty<NX10TouchSampleInput>(), t0.AddSeconds(60));
            NX10TouchKinematicsSnapshot snap = tracker.GetSnapshot(t0.AddSeconds(60));
            Assert.AreEqual(0f, snap.TouchEma10s, 1e-4f);
        }

        [Test]
        public void IdleFirst180Seconds_DoesNotPrematurelyBrickBaseline_LocksOnceMinimumTapsRecorded()
        {
            var tracker = new NX10TouchKinematicsTracker(_baselinePath);
            var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

            // Player idles on title screen for 180s with 0 taps -> must NOT lock with 0 samples
            tracker.AdvanceActiveTime(180.0);
            Assert.IsFalse(tracker.IsBaselineLocked);

            // First 4 taps still keep baseline open; 5th tap locks immediately
            double[] durs = { 100.0, 200.0, 300.0, 400.0, 500.0 };
            for (int i = 0; i < durs.Length; i++)
            {
                DateTime st = t0.AddSeconds(200 + i * 5);
                tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"i{i}", "down", 2.0 + i) }, st);
                tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"i{i}", "up", 2.0 + i) }, st.AddMilliseconds(durs[i]));
                Assert.AreEqual(i == 4, tracker.IsBaselineLocked);
            }

            // Locked baseline produces exact z-score on next tap
            tracker.ResetSessionState();
            DateTime s2 = t0.AddSeconds(400);
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("x", "down", 2.0) }, s2);
            tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput("x", "up", 2.0) }, s2.AddMilliseconds(100.0));

            NX10TouchKinematicsSnapshot snap = tracker.GetSnapshot(s2.AddMilliseconds(100.0));
            Assert.AreEqual(1f, snap.HasZDurEma15s);
            Assert.AreEqual(-1.264911f, snap.ZDurEma15s, 1e-4f);
        }
    }
}
