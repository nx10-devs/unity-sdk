using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

namespace NX10Legacy.Tests
{
    public class LunaGateAnswerTests
    {
        private const string ModelAskedLog = "Cannot start inference";

        private GameObject _root;
        private NX10Manager _manager;
        private NX10TelemetryManager _telemetry;
        private NX10InferenceManager _inference;
        private string _tempDir;
        private int _modelAsks;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "nx10_luna_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);

            _root = new GameObject("NX10_LunaGateTestRig");

            var netGo = new GameObject("NX10NetworkingManager");
            netGo.transform.SetParent(_root.transform);
            netGo.AddComponent<NX10NetworkingManager>();

            var telGo = new GameObject("NX10TelemetryManager");
            telGo.transform.SetParent(_root.transform);
            telGo.AddComponent<NativeGyro>();
            telGo.AddComponent<NativeScale>();
            telGo.AddComponent<NativeAccelerometer>();
            telGo.AddComponent<NativeMagnetometer>();
            telGo.AddComponent<NativeTouch>();
            _telemetry = telGo.AddComponent<NX10TelemetryManager>();

            var attrGo = new GameObject("NX10AttributesManager");
            attrGo.transform.SetParent(_root.transform);
            attrGo.AddComponent<NX10AttributesManager>();

            var infGo = new GameObject("NX10InferenceManager");
            infGo.transform.SetParent(_root.transform);
            _inference = infGo.AddComponent<NX10InferenceManager>();

            _manager = _root.AddComponent<NX10Manager>();

            InvokeLifecycle(_telemetry, "Awake");
            InvokeLifecycle(_telemetry, "OnEnable");
            InvokeLifecycle(_inference, "Awake");
            InvokeLifecycle(_manager, "Awake");

            // The model is not ready in a test, and says so in the log each time it is asked.
            _modelAsks = 0;
            Application.logMessageReceived += CountModelAsks;
        }

        [TearDown]
        public void TearDown()
        {
            Application.logMessageReceived -= CountModelAsks;

            if (_root != null)
            {
                InvokeLifecycle(_inference, "OnDestroy");
                InvokeLifecycle(_telemetry, "OnDisable");
                InvokeLifecycle(_telemetry, "OnDestroy");
                UnityEngine.Object.DestroyImmediate(_root);
            }

            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }

        private void CountModelAsks(string condition, string stackTrace, LogType type)
        {
            if (condition != null && condition.Contains(ModelAskedLog))
            {
                _modelAsks++;
            }
        }

        private static void InvokeLifecycle(object target, string methodName, params object[] args)
        {
            if (target == null) return;
            MethodInfo mi = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            mi?.Invoke(target, args);
        }

        private void StartSession()
        {
            var session = new NX10SDKSession();
            session.Initialize(new SessionStartData { token = "test-jwt" });
            _manager.SetSessionInitializedForTesting(session);
        }

        /// <summary>
        /// A locked tracker whose last minute, up to the second before now on the manager's clock, is the baseline's
        /// signal with the gyroscope scaled: 0.99 reads settled, 1.02 neutral.
        /// </summary>
        private static NX10LunaGateTracker TrackerAtTheClock(double gyroScale, string path = null)
        {
            long now = (long)Math.Floor(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
            NX10LunaGateTracker tracker = LunaGateFeed.Locked(path, now - 240);
            LunaGateFeed.Seconds(tracker, now - 60, 60, 30, 30, gyroScale);
            return tracker;
        }

        private List<NX10AdAnswer> Ask(NX10LunaGateMode mode)
        {
            var answers = new List<NX10AdAnswer>();
            _manager.ShouldShowAd(mode, answers.Add);
            return answers;
        }

        private static void AssertNoResult(NX10AdAnswer answer, NX10AdAnswerReason reason, NX10LunaGateMode mode)
        {
            Assert.IsFalse(answer.HasResult);
            Assert.IsFalse(answer.ShouldShow);
            Assert.AreEqual(0f, answer.Score);
            Assert.AreEqual(0f, answer.Threshold);
            Assert.IsNull(answer.Scores);
            Assert.AreEqual(reason, answer.Reason);
            Assert.AreEqual(mode, answer.Mode);
        }

        [TestCase(NX10LunaGateMode.Off, NX10LunaState.NotReady, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.Off, NX10LunaState.Unsteady, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.Off, NX10LunaState.Settled, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.Off, NX10LunaState.Neutral, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.Off, NX10LunaState.Flared, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.LogOnly, NX10LunaState.NotReady, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.LogOnly, NX10LunaState.Unsteady, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.LogOnly, NX10LunaState.Settled, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.LogOnly, NX10LunaState.Neutral, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.LogOnly, NX10LunaState.Flared, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.On, NX10LunaState.NotReady, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.On, NX10LunaState.Unsteady, false, NX10AdAnswerReason.GateUnsteady)]
        [TestCase(NX10LunaGateMode.On, NX10LunaState.Settled, false, NX10AdAnswerReason.GateSettled)]
        [TestCase(NX10LunaGateMode.On, NX10LunaState.Neutral, true, NX10AdAnswerReason.Model)]
        [TestCase(NX10LunaGateMode.On, NX10LunaState.Flared, true, NX10AdAnswerReason.Model)]
        public void ModelRuns_ForEachModeAndState(NX10LunaGateMode mode, NX10LunaState state, bool runs, NX10AdAnswerReason reason)
        {
            Assert.AreEqual(runs, NX10LunaGate.ModelRuns(mode, state, out NX10AdAnswerReason given));
            Assert.AreEqual(reason, given);
        }

        [Test]
        public void On_WithASettledReading_AnswersInTheSameCall_AndAsksTheModelNothing()
        {
            StartSession();
            _telemetry.SetLunaGateForTesting(TrackerAtTheClock(0.99));

            List<NX10AdAnswer> answers = Ask(NX10LunaGateMode.On);

            Assert.AreEqual(1, answers.Count);
            AssertNoResult(answers[0], NX10AdAnswerReason.GateSettled, NX10LunaGateMode.On);
            Assert.AreEqual(NX10LunaState.Settled, answers[0].Gate.State);
            Assert.AreEqual(0, _modelAsks);
        }

        [Test]
        public void On_WithAnUnsteadyReading_AnswersInTheSameCall_AndAsksTheModelNothing()
        {
            StartSession();

            // Locked a minute ago, and no second since: the window is empty.
            long now = (long)Math.Floor(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
            _telemetry.SetLunaGateForTesting(LunaGateFeed.Locked(null, now - 240));

            List<NX10AdAnswer> answers = Ask(NX10LunaGateMode.On);

            Assert.AreEqual(1, answers.Count);
            AssertNoResult(answers[0], NX10AdAnswerReason.GateUnsteady, NX10LunaGateMode.On);
            Assert.AreEqual(NX10LunaState.Unsteady, answers[0].Gate.State);
            Assert.AreEqual(0, answers[0].Gate.ValidSeconds);
            Assert.AreEqual(0, _modelAsks);
        }

        [Test]
        public void On_WithANeutralReading_AsksTheModel()
        {
            StartSession();
            _telemetry.SetLunaGateForTesting(TrackerAtTheClock(1.02));

            List<NX10AdAnswer> answers = Ask(NX10LunaGateMode.On);

            Assert.AreEqual(1, answers.Count);
            AssertNoResult(answers[0], NX10AdAnswerReason.ModelNotReady, NX10LunaGateMode.On);
            Assert.AreEqual(NX10LunaState.Neutral, answers[0].Gate.State);
            Assert.AreEqual(1, _modelAsks);
        }

        [Test]
        public void LogOnly_WithASettledReading_AsksTheModel_AndCarriesTheReading()
        {
            StartSession();
            _telemetry.SetLunaGateForTesting(TrackerAtTheClock(0.99));

            List<NX10AdAnswer> answers = Ask(NX10LunaGateMode.LogOnly);

            Assert.AreEqual(1, answers.Count);
            AssertNoResult(answers[0], NX10AdAnswerReason.ModelNotReady, NX10LunaGateMode.LogOnly);
            Assert.AreEqual(1, _modelAsks);

            // 2 ln 0.99 / 0.1 = -0.201 for both rotation scores.
            NX10LunaReading gate = answers[0].Gate;
            Assert.AreEqual(NX10LunaState.Settled, gate.State);
            Assert.AreEqual(string.Empty, gate.NotReadyWhy);
            Assert.AreEqual(10, gate.ValidSeconds);
            Assert.AreEqual(10, gate.ValidGyroSeconds);
            Assert.AreEqual(-0.201, gate.RotationEnergy, 1e-3);
            Assert.AreEqual(-0.201, gate.RotationTremor, 1e-3);
            Assert.AreEqual(180, gate.BaselineSeconds);
        }

        [Test]
        public void Off_DoesNotReadTheGate_AndAsksTheModel()
        {
            StartSession();
            _telemetry.SetLunaGateForTesting(TrackerAtTheClock(0.99));

            List<NX10AdAnswer> answers = Ask(NX10LunaGateMode.Off);

            Assert.AreEqual(1, answers.Count);
            AssertNoResult(answers[0], NX10AdAnswerReason.ModelNotReady, NX10LunaGateMode.Off);
            Assert.AreEqual(NX10LunaState.NotReady, answers[0].Gate.State);
            Assert.AreEqual("off", answers[0].Gate.NotReadyWhy);
            Assert.AreEqual(0, answers[0].Gate.BaselineSeconds);
            Assert.AreEqual(1, _modelAsks);
        }

        [TestCase(NX10LunaGateMode.Off)]
        [TestCase(NX10LunaGateMode.LogOnly)]
        [TestCase(NX10LunaGateMode.On)]
        public void WithNoSession_EveryModeAnswersNoSession(NX10LunaGateMode mode)
        {
            _telemetry.SetLunaGateForTesting(TrackerAtTheClock(0.99));

            List<NX10AdAnswer> answers = Ask(mode);

            Assert.AreEqual(1, answers.Count);
            AssertNoResult(answers[0], NX10AdAnswerReason.NoSession, mode);
            Assert.AreEqual(NX10LunaState.NotReady, answers[0].Gate.State);
            Assert.AreEqual("off", answers[0].Gate.NotReadyWhy);
            Assert.AreEqual(0, _modelAsks);
        }

        [Test]
        public void TrackerThatThrows_ReadsNotReady_AndTheModelDecides()
        {
            StartSession();
            NX10LunaGateTracker tracker = TrackerAtTheClock(0.99);
            tracker.SecondEnded = _ => throw new InvalidOperationException("thrown by the test");
            _telemetry.SetLunaGateForTesting(tracker);

            // The ask ends the tracker's open second, which throws here.
            List<NX10AdAnswer> answers = Ask(NX10LunaGateMode.On);

            Assert.AreEqual(1, answers.Count);
            AssertNoResult(answers[0], NX10AdAnswerReason.ModelNotReady, NX10LunaGateMode.On);
            Assert.AreEqual(NX10LunaState.NotReady, answers[0].Gate.State);
            Assert.AreEqual("error", answers[0].Gate.NotReadyWhy);
            Assert.AreEqual(1, _modelAsks);

            // The tracker is dropped: the next reading is the same.
            NX10LunaReading next = _telemetry.ReadLunaGate();
            Assert.AreEqual(NX10LunaState.NotReady, next.State);
            Assert.AreEqual("error", next.NotReadyWhy);
        }

        [Test]
        public void ResetLunaGateBaseline_TakesTheFileAway_AndStartsFromNothing()
        {
            string path = Path.Combine(_tempDir, "LunaGate", "baseline_v1.json");
            _telemetry.SetLunaGateForTesting(TrackerAtTheClock(0.99, path));
            Assert.IsTrue(File.Exists(path));
            Assert.AreEqual(NX10LunaState.Settled, _telemetry.ReadLunaGate().State);

            _telemetry.ResetLunaGateBaseline();

            Assert.IsFalse(File.Exists(path));
            NX10LunaReading after = _telemetry.ReadLunaGate();
            Assert.AreEqual(NX10LunaState.NotReady, after.State);
            Assert.AreEqual("calibrating", after.NotReadyWhy);
            Assert.AreEqual(0, after.BaselineSeconds);
        }

        [Test]
        public void ToEventFields_GivesTheThirteenKeys_WithNumbersRoundedToThreePlaces()
        {
            var reading = new NX10LunaReading(
                NX10LunaState.Settled, string.Empty, 9, 8, 0.17647f, 0.12349f, -0.2010f, 0.3996f, 0.00049f, 0.6546f, 180);
            var answer = new NX10AdAnswer(
                true, true, 0.8f, 0.5f, new[] { 0.8f }, NX10AdAnswerReason.Model, NX10LunaGateMode.LogOnly, reading);

            Dictionary<string, object> fields = answer.ToEventFields();

            CollectionAssert.AreEquivalent(
                new[]
                {
                    "luna_mode", "luna_state", "luna_not_ready_why", "luna_reason", "luna_valid_seconds",
                    "luna_valid_gyro_seconds", "luna_rate_spread", "luna_z_lt", "luna_z_re", "luna_z_rt",
                    "luna_z_post", "luna_distance", "luna_baseline_seconds"
                },
                fields.Keys);
            Assert.AreEqual("log_only", fields["luna_mode"]);
            Assert.AreEqual("settled", fields["luna_state"]);
            Assert.AreEqual(string.Empty, fields["luna_not_ready_why"]);
            Assert.AreEqual("model", fields["luna_reason"]);
            Assert.AreEqual(9, fields["luna_valid_seconds"]);
            Assert.AreEqual(8, fields["luna_valid_gyro_seconds"]);
            Assert.AreEqual(0.176, (double)fields["luna_rate_spread"], 1e-9);
            Assert.AreEqual(0.123, (double)fields["luna_z_lt"], 1e-9);
            Assert.AreEqual(-0.201, (double)fields["luna_z_re"], 1e-9);
            Assert.AreEqual(0.4, (double)fields["luna_z_rt"], 1e-9);
            Assert.AreEqual(0.0, (double)fields["luna_z_post"], 1e-9);
            Assert.AreEqual(0.655, (double)fields["luna_distance"], 1e-9);
            Assert.AreEqual(180, fields["luna_baseline_seconds"]);

            Assert.AreNotSame(fields, answer.ToEventFields());
        }

        [Test]
        public void ToEventFields_GivesEachWordOfTheModesTheStatesAndTheReasons()
        {
            Assert.AreEqual("off", Fields(NX10LunaGateMode.Off, NX10LunaState.NotReady, NX10AdAnswerReason.Model)["luna_mode"]);
            Assert.AreEqual("log_only", Fields(NX10LunaGateMode.LogOnly, NX10LunaState.NotReady, NX10AdAnswerReason.Model)["luna_mode"]);
            Assert.AreEqual("on", Fields(NX10LunaGateMode.On, NX10LunaState.NotReady, NX10AdAnswerReason.Model)["luna_mode"]);

            Assert.AreEqual("not_ready", Fields(NX10LunaGateMode.On, NX10LunaState.NotReady, NX10AdAnswerReason.Model)["luna_state"]);
            Assert.AreEqual("unsteady", Fields(NX10LunaGateMode.On, NX10LunaState.Unsteady, NX10AdAnswerReason.Model)["luna_state"]);
            Assert.AreEqual("settled", Fields(NX10LunaGateMode.On, NX10LunaState.Settled, NX10AdAnswerReason.Model)["luna_state"]);
            Assert.AreEqual("neutral", Fields(NX10LunaGateMode.On, NX10LunaState.Neutral, NX10AdAnswerReason.Model)["luna_state"]);
            Assert.AreEqual("flared", Fields(NX10LunaGateMode.On, NX10LunaState.Flared, NX10AdAnswerReason.Model)["luna_state"]);

            Assert.AreEqual("model", Fields(NX10LunaGateMode.On, NX10LunaState.Neutral, NX10AdAnswerReason.Model)["luna_reason"]);
            Assert.AreEqual("no_session", Fields(NX10LunaGateMode.On, NX10LunaState.Neutral, NX10AdAnswerReason.NoSession)["luna_reason"]);
            Assert.AreEqual("model_not_ready", Fields(NX10LunaGateMode.On, NX10LunaState.Neutral, NX10AdAnswerReason.ModelNotReady)["luna_reason"]);
            Assert.AreEqual("gate_unsteady", Fields(NX10LunaGateMode.On, NX10LunaState.Neutral, NX10AdAnswerReason.GateUnsteady)["luna_reason"]);
            Assert.AreEqual("gate_settled", Fields(NX10LunaGateMode.On, NX10LunaState.Neutral, NX10AdAnswerReason.GateSettled)["luna_reason"]);

            Dictionary<string, object> notReady = NX10AdAnswer
                .NoResult(NX10AdAnswerReason.ModelNotReady, NX10LunaGateMode.On, NX10LunaReading.NotReady("calibrating", 42))
                .ToEventFields();
            Assert.AreEqual("calibrating", notReady["luna_not_ready_why"]);
            Assert.AreEqual(42, notReady["luna_baseline_seconds"]);
            Assert.AreEqual(0.0, (double)notReady["luna_distance"], 0.0);

            // An answer that was made with no reading has a word that is not null.
            Assert.AreEqual(string.Empty, default(NX10AdAnswer).ToEventFields()["luna_not_ready_why"]);
        }

        private static Dictionary<string, object> Fields(NX10LunaGateMode mode, NX10LunaState state, NX10AdAnswerReason reason)
        {
            var reading = new NX10LunaReading(state, string.Empty, 0, 0, 0f, 0f, 0f, 0f, 0f, 0f, 0);
            return NX10AdAnswer.NoResult(reason, mode, reading).ToEventFields();
        }
    }
}
