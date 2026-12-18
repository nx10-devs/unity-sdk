using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace NX10Legacy.Tests
{
    public class MacroFeatureRefreshTests
    {
        private const string TestMetricsEndpoint = "https://control-plane.affectstack-stage.com/routes/metrics";
        private const string TestBearerToken = "test-session-jwt-token";

        private GameObject _sdkRoot;
        private NX10Manager _manager;
        private NX10NetworkingManager _networking;
        private NX10TelemetryManager _telemetry;
        private NX10InferenceManager _inference;
        private NX10AttributesManager _attributes;

        private DateTime _mockUtcNow;

        [SetUp]
        public void SetUp()
        {
            _mockUtcNow = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
            NX10SystemClock.SetUtcNowForTesting(() => _mockUtcNow);

            _sdkRoot = new GameObject("NX10_MacroRefreshTestRig");

            var netGo = new GameObject("NX10NetworkingManager");
            netGo.transform.SetParent(_sdkRoot.transform);
            _networking = netGo.AddComponent<NX10NetworkingManager>();

            var telGo = new GameObject("NX10TelemetryManager");
            telGo.transform.SetParent(_sdkRoot.transform);
            telGo.AddComponent<NativeGyro>();
            telGo.AddComponent<NativeScale>();
            telGo.AddComponent<NativeAccelerometer>();
            telGo.AddComponent<NativeMagnetometer>();
            telGo.AddComponent<NativeTouch>();
            _telemetry = telGo.AddComponent<NX10TelemetryManager>();

            var attrGo = new GameObject("NX10AttributesManager");
            attrGo.transform.SetParent(_sdkRoot.transform);
            _attributes = attrGo.AddComponent<NX10AttributesManager>();

            var infGo = new GameObject("NX10InferenceManager");
            infGo.transform.SetParent(_sdkRoot.transform);
            _inference = infGo.AddComponent<NX10InferenceManager>();

            _manager = _sdkRoot.AddComponent<NX10Manager>();

            InvokeLifecycleMethod(_telemetry, "Awake");
            InvokeLifecycleMethod(_telemetry, "OnEnable");
            InvokeLifecycleMethod(_inference, "Awake");
            InvokeLifecycleMethod(_manager, "Awake");

            _networking.MetricsEndpointOverride = TestMetricsEndpoint;
        }

        [TearDown]
        public void TearDown()
        {
            NX10SystemClock.SetUtcNowForTesting(null);

            if (_networking != null)
            {
                _networking.CancelMetricsRefresh();
            }

            if (_sdkRoot != null)
            {
                InvokeLifecycleMethod(_inference, "OnDestroy");
                InvokeLifecycleMethod(_telemetry, "OnDisable");
                InvokeLifecycleMethod(_telemetry, "OnDestroy");
                InvokeLifecycleMethod(_manager, "OnDestroy");
                UnityEngine.Object.DestroyImmediate(_sdkRoot);
            }
        }

        private static void InvokeLifecycleMethod(object target, string methodName, params object[] args)
        {
            if (target == null) return;
            MethodInfo mi = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            mi?.Invoke(target, args);
        }

        private NX10SDKSession SeedActiveSession(Dictionary<string, float> initialMetrics = null)
        {
            var session = new NX10SDKSession();
            session.Initialize(new SessionStartData
            {
                token = TestBearerToken,
                metrics = initialMetrics ?? new Dictionary<string, float>
                {
                    { "interstitial-ad-count", 10f },
                    { "interstitial-quit-count", 2f },
                    { "completed-session-count", 4f },
                    { "historical-median-active-seconds", 180f },
                    { "historical-median-event-add-per-minute", 5.5f },
                }
            });

            _manager.SetSessionInitializedForTesting(session);
            // Set acquisitionWindowSize > 0 without starting background sensor threads unless needed
            _telemetry.SetTelemetryVariables(null, null, null, null, null, 10, false, 326f);
            return session;
        }

        private static bool StepEnumeratorChain(Stack<IEnumerator> stack)
        {
            while (stack.Count > 0)
            {
                IEnumerator top = stack.Peek();
                if (!top.MoveNext())
                {
                    stack.Pop();
                    continue;
                }

                if (top.Current is IEnumerator nested)
                {
                    stack.Push(nested);
                    continue;
                }

                return true;
            }

            return false;
        }

        private static IEnumerator EmptyRoutine()
        {
            yield break;
        }

        private static IEnumerator SingleYieldRoutine()
        {
            yield return null;
        }

        [Test]
        public void Config_GetMetricsEndpoint_UsesControlPlaneRoutesMetrics()
        {
            var config = ScriptableObject.CreateInstance<NX10Config>();
            try
            {
                config.editorTarget = KeyType.Staging;
                config.devBuildTarget = KeyType.Staging;
                config.releaseBuildTarget = KeyType.Staging;
                Assert.AreEqual("https://control-plane.affectstack-stage.com/routes/metrics", config.GetMetricsEndPoint());

                config.editorTarget = KeyType.Production;
                config.devBuildTarget = KeyType.Production;
                config.releaseBuildTarget = KeyType.Production;
                Assert.AreEqual("https://control-plane.affectstack.com/routes/metrics", config.GetMetricsEndPoint());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(config);
            }
        }

        [Test]
        public void PauseAtOrUnder300Seconds_PreservesLocalMacroFeatures_AndDoesNotRefetchMetrics()
        {
            SeedActiveSession();
            _manager.AutoTrackAppLifecycle = true;

            int metricsFetchCalls = 0;
            _networking.MetricsTransportOverride = (uri, token, done) =>
            {
                metricsFetchCalls++;
                done(true, "{\"data\":{\"metrics\":{\"completed-session-count\":99}}}");
                return EmptyRoutine();
            };

            _manager.StartTelemetry();

            // Simulate 60s of active play with 2 custom events + 1 interstitial ad
            _mockUtcNow = _mockUtcNow.AddSeconds(30);
            _manager.SendEvent("hand_dealt");
            _manager.SendEvent("hand_won");
            _mockUtcNow = _mockUtcNow.AddSeconds(30);
            _manager.StartAd(NX10AdSetType.Interstitial);

            // Pause at t = 60s
            InvokeLifecycleMethod(_manager, "OnApplicationPause", true);

            // Resume after exactly 300.0s (threshold is strictly > 300s)
            _mockUtcNow = _mockUtcNow.AddSeconds(300.0);
            InvokeLifecycleMethod(_manager, "OnApplicationPause", false);

            Assert.AreEqual(0, metricsFetchCalls, "Inactivity of <= 300s must not trigger /routes/metrics");

            Dictionary<string, float[]> tensors = _inference.CaptureTensorArraysForTesting();

            // 3 gameplay events + app_backgrounded + app_foregrounded = 5 events in the same deployment session
            Assert.AreEqual(5f, tensors["current_session_event_add_prior_count"][0], 0.001f);
            // Pre-pause events are >= 300s old; only app_foregrounded at t = 360s is within the last 60s
            Assert.AreEqual(1f, tensors["recent_60s_event_add_count"][0], 0.001f);
            // Interstitial happened at t = 60s; resume is at t = 360s -> 300s ago
            Assert.AreEqual(300f, tensors["seconds_since_previous_interstitial"][0], 0.01f);
            // Total elapsed deployment session time = 60s + 300s = 360s
            Assert.AreEqual(360f, tensors["elapsed_session_seconds"][0], 0.01f);
            // Cloud metrics unchanged
            Assert.AreEqual(4f, tensors["prior_sessions_count"][0], 0.001f);
        }

        [UnityTest]
        public IEnumerator PauseOver300Seconds_ResetsLocalMacroFeatures_AndRefetchesCloudMetrics()
        {
            SeedActiveSession();
            _manager.AutoTrackAppLifecycle = true;

            string capturedUri = null;
            string capturedToken = null;
            int fetchCount = 0;

            _networking.MetricsTransportOverride = (uri, token, done) =>
            {
                fetchCount++;
                capturedUri = uri;
                capturedToken = token;
                done(true, @"{
                    ""data"": {
                        ""metrics"": {
                            ""interstitial-ad-count"": 11.0,
                            ""interstitial-quit-count"": 3.0,
                            ""completed-session-count"": 5.0,
                            ""historical-median-active-seconds"": 210.5,
                            ""historical-median-event-add-per-minute"": 6.25
                        }
                    }
                }");
                return EmptyRoutine();
            };

            _manager.StartTelemetry();

            _mockUtcNow = _mockUtcNow.AddSeconds(45);
            _manager.SendEvent("round_started");
            _manager.StartAd(NX10AdSetType.Interstitial);

            // Background the app
            InvokeLifecycleMethod(_manager, "OnApplicationPause", true);

            // Exceed 300s inactivity (300.1s)
            _mockUtcNow = _mockUtcNow.AddSeconds(300.1);
            InvokeLifecycleMethod(_manager, "OnApplicationPause", false);

            // Allow nested coroutine slice to complete
            yield return null;

            Assert.AreEqual(1, fetchCount, "Expected exactly 1 GET /routes/metrics call after >300s pause");
            Assert.AreEqual(TestMetricsEndpoint, capturedUri);
            Assert.AreEqual(TestBearerToken, capturedToken);
            Assert.AreEqual(_mockUtcNow, _manager.CurrentSession.MetricsLastUpdatedUtc);

            Dictionary<string, float[]> tensors = _inference.CaptureTensorArraysForTesting();

            // Local macro features restarted before app_foregrounded:
            // - elapsed_session_seconds restarted at 0
            // - seconds_since_previous_interstitial cleared to -1 (no interstitial in new deployment session)
            // - current_session_event_add_prior_count == 1 (the app_foregrounded event of the new deployment session)
            // - recent_60s_event_add_count == 1 (falls back to new session count while elapsed < 60s)
            Assert.AreEqual(0f, tensors["elapsed_session_seconds"][0], 0.01f);
            Assert.AreEqual(-1f, tensors["seconds_since_previous_interstitial"][0], 0.01f);
            Assert.AreEqual(1f, tensors["current_session_event_add_prior_count"][0], 0.001f);
            Assert.AreEqual(1f, tensors["recent_60s_event_add_count"][0], 0.001f);

            // Refreshed cloud macro features applied
            Assert.AreEqual(11f, tensors["prior_interstitial_count"][0], 0.001f);
            Assert.AreEqual(3f, tensors["prior_interstitial_quit_count"][0], 0.001f);
            Assert.AreEqual(5f, tensors["prior_sessions_count"][0], 0.001f);
            Assert.AreEqual(210.5f, tensors["historical_median_active_seconds"][0], 0.001f);
            Assert.AreEqual(6.25f, tensors["historical_median_event_add_per_active_minute"][0], 0.001f);
        }

        [UnityTest]
        public IEnumerator ManualStopAndStartTelemetryOver300Seconds_ResetsLocalFeatures_AndRefetchesMetrics()
        {
            SeedActiveSession();
            _manager.AutoTrackAppLifecycle = false;

            int fetchCount = 0;
            _networking.MetricsTransportOverride = (uri, token, done) =>
            {
                fetchCount++;
                done(true, "{\"data\":{\"metrics\":{\"completed-session-count\":8,\"interstitial-ad-count\":20,\"interstitial-quit-count\":1,\"historical-median-active-seconds\":95,\"historical-median-event-add-per-minute\":4.0}}}");
                return EmptyRoutine();
            };

            _manager.StartTelemetry();
            _mockUtcNow = _mockUtcNow.AddSeconds(20);
            _manager.SendEvent("bet_placed");
            _manager.StartAd(NX10AdSetType.Interstitial);

            // Stop telemetry manually without backgrounding
            _manager.StopTelemetry();

            // Remain inactive without telemetry for 310s
            _mockUtcNow = _mockUtcNow.AddSeconds(310);
            _manager.StartTelemetry();

            yield return null;

            Assert.AreEqual(1, fetchCount);

            Dictionary<string, float[]> tensors = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(0f, tensors["elapsed_session_seconds"][0], 0.01f);
            Assert.AreEqual(-1f, tensors["seconds_since_previous_interstitial"][0], 0.01f);
            Assert.AreEqual(0f, tensors["current_session_event_add_prior_count"][0], 0.001f);
            Assert.AreEqual(0f, tensors["recent_60s_event_add_count"][0], 0.001f);
            Assert.AreEqual(8f, tensors["prior_sessions_count"][0], 0.001f);
            Assert.AreEqual(20f, tensors["prior_interstitial_count"][0], 0.001f);
        }

        [Test]
        public void FailedMetricsRefetch_RetainsCurrentValuesAsFallback_AndRetriesWithExponentialBackoffUntilSuccess()
        {
            NX10SDKSession session = SeedActiveSession();

            var recordedDelays = new List<float>();
            int attempt = 0;

            _networking.MetricsTransportOverride = (uri, token, done) =>
            {
                attempt++;
                switch (attempt)
                {
                    case 1:
                        // Network error
                        done(false, string.Empty);
                        break;
                    case 2:
                        // Malformed JSON on 200
                        done(true, "{not-valid-json");
                        break;
                    case 3:
                        // Missing metrics payload on 200
                        done(true, "{\"data\":{}}");
                        break;
                    default:
                        // Attempt 4 succeeds!
                        done(true, @"{
                            ""data"": {
                                ""metrics"": {
                                    ""interstitial-ad-count"": 25.0,
                                    ""interstitial-quit-count"": 4.0,
                                    ""completed-session-count"": 9.0,
                                    ""historical-median-active-seconds"": 300.0,
                                    ""historical-median-event-add-per-minute"": 7.5
                                }
                            }
                        }");
                        break;
                }
                return EmptyRoutine();
            };

            _networking.MetricsRetryWaitOverride = delaySeconds =>
            {
                recordedDelays.Add(delaySeconds);

                // While failing/retrying, fallback values MUST remain intact!
                Dictionary<string, float[]> fallbackTensors = _inference.CaptureTensorArraysForTesting();
                Assert.AreEqual(10f, fallbackTensors["prior_interstitial_count"][0], 0.001f);
                Assert.AreEqual(2f, fallbackTensors["prior_interstitial_quit_count"][0], 0.001f);
                Assert.AreEqual(4f, fallbackTensors["prior_sessions_count"][0], 0.001f);
                Assert.AreEqual(180f, fallbackTensors["historical_median_active_seconds"][0], 0.001f);
                Assert.AreEqual(5.5f, fallbackTensors["historical_median_event_add_per_active_minute"][0], 0.001f);

                return SingleYieldRoutine();
            };

            bool? finalOutcome = null;
            IEnumerator routine = _networking.RefreshMetricsRoutine(
                TestMetricsEndpoint,
                session,
                0,
                () => _manager.IsSessionValid,
                succeeded => finalOutcome = succeeded);

            var stack = new Stack<IEnumerator>();
            stack.Push(routine);
            int safetySteps = 0;
            while (StepEnumeratorChain(stack) && safetySteps++ < 100) { }

            Assert.AreEqual(4, attempt, "Should retry 3 failures and stop immediately on the 4th (successful) attempt");
            Assert.AreEqual(true, finalOutcome);
            Assert.AreEqual(3, recordedDelays.Count, "Expected 3 backoff waits prior to the 4th attempt");

            // Verify exponential backoff bounds (2s, 4s, 8s +/- 20% jitter)
            Assert.That(recordedDelays[0], Is.InRange(1.6f, 2.4f));
            Assert.That(recordedDelays[1], Is.InRange(3.2f, 4.8f));
            Assert.That(recordedDelays[2], Is.InRange(6.4f, 9.6f));

            // Verify high retry counts cap cleanly at MetricsRetryMaxDelaySeconds (60s)
            Assert.AreEqual(60f, NX10NetworkingManager.ComputeBackoffDelaySeconds(20, 1.0f), 0.001f);
            Assert.That(NX10NetworkingManager.ComputeBackoffDelaySeconds(20, 0.0f), Is.InRange(48f, 60f));

            // Verify refreshed metrics are now active
            Dictionary<string, float[]> updatedTensors = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(25f, updatedTensors["prior_interstitial_count"][0], 0.001f);
            Assert.AreEqual(4f, updatedTensors["prior_interstitial_quit_count"][0], 0.001f);
            Assert.AreEqual(9f, updatedTensors["prior_sessions_count"][0], 0.001f);
            Assert.AreEqual(300f, updatedTensors["historical_median_active_seconds"][0], 0.001f);
            Assert.AreEqual(7.5f, updatedTensors["historical_median_event_add_per_active_minute"][0], 0.001f);
        }

        [Test]
        public void StopSession_StopsRetryLoopImmediately_AndRetainsFallbackMetrics()
        {
            NX10SDKSession session = SeedActiveSession();

            int attempts = 0;
            _networking.MetricsTransportOverride = (uri, token, done) =>
            {
                attempts++;
                done(false, string.Empty);
                return EmptyRoutine();
            };

            _networking.MetricsRetryWaitOverride = _ =>
            {
                if (attempts == 2)
                {
                    _manager.StopSession();
                }
                return SingleYieldRoutine();
            };

            bool? completedOutcome = null;
            IEnumerator routine = _networking.RefreshMetricsRoutine(
                TestMetricsEndpoint,
                session,
                0,
                () => _manager.IsSessionValid,
                succeeded => completedOutcome = succeeded);

            var stack = new Stack<IEnumerator>();
            stack.Push(routine);
            int safetySteps = 0;
            while (StepEnumeratorChain(stack) && safetySteps++ < 100) { }

            Assert.AreEqual(2, attempts, "Retry loop must terminate once StopSession invalidates the session");
            Assert.AreEqual(false, completedOutcome);
            Assert.AreEqual(4f, session.GetMetric("completed-session-count"), 0.001f);
        }

        [Test]
        public void Recent60sEventAddCount_Under60Seconds_FallsBackToCurrentSessionPriorCount()
        {
            SeedActiveSession();
            _manager.AutoTrackAppLifecycle = false;
            _manager.StartTelemetry();

            Assert.AreEqual(0f, _inference.CaptureTensorArraysForTesting()["recent_60s_event_add_count"][0], 0.001f);
            Assert.AreEqual(0, _manager.LocalRecent60sEventAddCount);

            _mockUtcNow = _mockUtcNow.AddSeconds(15);
            _manager.SendEvent("hand_dealt");
            _manager.SendEvent("player_hit");

            _mockUtcNow = _mockUtcNow.AddSeconds(44.999); // t = 59.999s (< 60s)
            _manager.SendOutcomeEvent("reward_offer", NX10Manager.Outcome.Converted);

            Dictionary<string, float[]> tensors = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(3f, tensors["current_session_event_add_prior_count"][0], 0.001f);
            Assert.AreEqual(3f, tensors["recent_60s_event_add_count"][0], 0.001f);
            Assert.AreEqual(3, _manager.LocalRecent60sEventAddCount);
        }

        [Test]
        public void Recent60sEventAddCount_RollingWindowAndInclusive60SecondBoundary()
        {
            DateTime t0 = _mockUtcNow;
            SeedActiveSession();
            _manager.AutoTrackAppLifecycle = false;
            _manager.StartTelemetry();

            // Event 1 at t = 0.0s
            _manager.SendEvent("event_t0");

            // Events 2 & 3 at t = 10.0s
            _mockUtcNow = t0.AddSeconds(10.0);
            _manager.SendEvent("event_t10_a");
            _manager.SendEvent("event_t10_b");

            // Event 4 at t = 50.0s
            _mockUtcNow = t0.AddSeconds(50.0);
            _manager.SendEvent("event_t50");

            // Exact 60.0s boundary from t0: event_t0 is exactly 60.0s old (inclusive <= 60s)
            _mockUtcNow = t0.AddSeconds(60.0);
            Dictionary<string, float[]> at60 = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(4f, at60["current_session_event_add_prior_count"][0], 0.001f);
            Assert.AreEqual(4f, at60["recent_60s_event_add_count"][0], 0.001f);

            // At t = 60.001s: event_t0 (> 60s old) drops out
            _mockUtcNow = t0.AddSeconds(60.001);
            Dictionary<string, float[]> after60 = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(4f, after60["current_session_event_add_prior_count"][0], 0.001f);
            Assert.AreEqual(3f, after60["recent_60s_event_add_count"][0], 0.001f);

            // At t = 70.0s: events at t = 10.0s are exactly 60.0s old (still included)
            _mockUtcNow = t0.AddSeconds(70.0);
            Assert.AreEqual(3f, _inference.CaptureTensorArraysForTesting()["recent_60s_event_add_count"][0], 0.001f);

            // At t = 70.001s: events at t = 10.0s age out; only event_t50 remains
            _mockUtcNow = t0.AddSeconds(70.001);
            Assert.AreEqual(1f, _inference.CaptureTensorArraysForTesting()["recent_60s_event_add_count"][0], 0.001f);

            // At t = 110.001s: all events have aged out of 60s window, while session prior count remains 4
            _mockUtcNow = t0.AddSeconds(110.001);
            Dictionary<string, float[]> allAgedOut = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(4f, allAgedOut["current_session_event_add_prior_count"][0], 0.001f);
            Assert.AreEqual(0f, allAgedOut["recent_60s_event_add_count"][0], 0.001f);
        }

        [Test]
        public void Recent60sEventAddCount_TracksEventsAcrossStoppedTelemetryWithinSameDeploymentSession()
        {
            DateTime t0 = _mockUtcNow;
            SeedActiveSession();
            _manager.AutoTrackAppLifecycle = false;

            // Event fired at t = 5s BEFORE StartTelemetry()
            _mockUtcNow = t0.AddSeconds(5.0);
            _manager.SendEvent("pre_telemetry_event");

            _mockUtcNow = t0.AddSeconds(10.0);
            _manager.StartTelemetry();

            _mockUtcNow = t0.AddSeconds(20.0);
            _manager.SendEvent("in_window_event");

            _mockUtcNow = t0.AddSeconds(25.0);
            _manager.StopTelemetry();

            // Event fired while telemetry is stopped
            _mockUtcNow = t0.AddSeconds(40.0);
            _manager.SendEvent("between_windows_event");

            _mockUtcNow = t0.AddSeconds(45.0);
            _manager.StartTelemetry();

            // At t = 62s: all 3 events (5s, 20s, 40s) are <= 60s old
            _mockUtcNow = t0.AddSeconds(62.0);
            Dictionary<string, float[]> at62 = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(3f, at62["current_session_event_add_prior_count"][0], 0.001f);
            Assert.AreEqual(3f, at62["recent_60s_event_add_count"][0], 0.001f);

            // At t = 66s: pre_telemetry_event at 5s is 61s old and drops out
            _mockUtcNow = t0.AddSeconds(66.0);
            Dictionary<string, float[]> at66 = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(3f, at66["current_session_event_add_prior_count"][0], 0.001f);
            Assert.AreEqual(2f, at66["recent_60s_event_add_count"][0], 0.001f);
        }

        [UnityTest]
        public IEnumerator InputTensorFiltering_BuildsOnlyModelInputs_AndPotatoRushModelIgnoresExtraTensors()
        {
            SeedActiveSession();
            _manager.AutoTrackAppLifecycle = false;
            _manager.StartTelemetry();

            _mockUtcNow = _mockUtcNow.AddSeconds(10.0);
            _manager.SendEvent("hand_dealt");

            var mdrsRequiredInputs = new HashSet<string>(StringComparer.Ordinal)
            {
                "recent_60s_event_add_count",
                "current_session_event_add_prior_count",
                "elapsed_session_seconds",
                "is_ios"
            };

            Dictionary<string, float[]> filtered = _inference.CaptureTensorArraysForTesting(0.0, mdrsRequiredInputs);
            Assert.AreEqual(4, filtered.Count);
            Assert.IsTrue(filtered.ContainsKey("recent_60s_event_add_count"));
            Assert.IsFalse(filtered.ContainsKey("seconds_since_previous_interstitial"));
            Assert.AreEqual(1f, filtered["recent_60s_event_add_count"][0], 0.001f);

            string onnxPath = Path.GetFullPath("Packages/NX10/potato_rush_poc_twotower.onnx");
            if (File.Exists(onnxPath))
            {
                _inference.Service.LoadFromFile(onnxPath);
                Assert.IsFalse(_inference.Service.HasInput("recent_60s_event_add_count"));
                Assert.IsTrue(_inference.Service.HasInput("seconds_since_previous_interstitial"));

                float[] prediction = null;
                _inference.RunInference(result => prediction = result, maxMsPerFrame: 1000f);
                while (_inference.IsInferring)
                {
                    yield return null;
                }

                Assert.IsNotNull(prediction);
                Assert.Greater(prediction.Length, 0);
                Assert.Greater(_inference.LastUsedInputs.Count, 0);

                var usedNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (NX10InferenceInputSummary summary in _inference.LastUsedInputs)
                {
                    usedNames.Add(summary.Name);
                }

                Assert.IsTrue(usedNames.Contains("seconds_since_previous_interstitial"));
                Assert.IsFalse(usedNames.Contains("recent_60s_event_add_count"));
                Assert.IsFalse(usedNames.Contains("curr_session_iap_converted_prior"));
            }
        }

        [Test]
        public void PurchaseLocalMetrics_CountsOnlyConvertedIap_AndOnlySoftCurrencySpendEvents()
        {
            SeedActiveSession();
            _manager.AutoTrackAppLifecycle = false;
            _manager.StartTelemetry();

            // Non-qualifying IAP / outcome events (must NOT increment curr_session_iap_converted_prior)
            _manager.SendEvent("in_app_purchase", new Dictionary<string, object> { { "sku", "pack_1" } });
            _manager.SendOutcomeEvent("in_app_purchase", NX10Manager.Outcome.UnConverted, new Dictionary<string, object> { { "sku", "pack_1" } });
            _manager.SendOutcomeEvent("no_ads_purchased", NX10Manager.Outcome.Converted);

            // Qualifying converted IAP #1
            _manager.SendOutcomeEvent("in_app_purchase", NX10Manager.Outcome.Converted, new Dictionary<string, object> { { "sku", "pack_1" } });

            // Qualifying converted IAP #2 while sensor telemetry is stopped (e.g. store overlay)
            _manager.StopTelemetry();
            _manager.SendOutcomeEvent("in_app_purchase", NX10Manager.Outcome.Converted, new Dictionary<string, object> { { "sku", "pack_2" } });
            _manager.StartTelemetry();

            // Qualifying soft-currency spend events (counts event occurrences, NOT amount)
            _manager.SendEvent("virtual_currency_spent", new Dictionary<string, object>
            {
                { "currency", "coins" },
                { "amount", 500 }
            });
            _manager.SendEvent("virtual_currency_spent", new Dictionary<string, object>
            {
                { "type", "chips" },
                { "amount", 250 }
            });
            _manager.SendEvent("virtual_currency_spent"); // COALESCE(currency, type, "soft") -> "soft"
            _manager.SendEvent("virtual_currency_spent", new Dictionary<string, object>
            {
                { "currency", "gold" },
                { "is_hard_currency", false }
            });

            // Non-qualifying hard-currency spend & earn events (must NOT increment curr_session_soft_currency_spend_prior)
            _manager.SendEvent("virtual_currency_spent", new Dictionary<string, object> { { "currency", "gold" }, { "amount", 50 } });
            _manager.SendEvent("virtual_currency_spent", new Dictionary<string, object> { { "currency", "Diamonds" }, { "amount", 10 } });
            _manager.SendEvent("virtual_currency_spent", new Dictionary<string, object> { { "type", "GEMS" }, { "amount", 5 } });
            _manager.SendEvent("virtual_currency_spent", new Dictionary<string, object> { { "currency", "  rubies  " }, { "amount", 3 } });
            _manager.SendEvent("virtual_currency_spent", new Dictionary<string, object> { { "currency", "coins" }, { "is_hard_currency", true } });
            _manager.SendEvent("virtual_currency_gained", new Dictionary<string, object> { { "currency", "coins" }, { "amount", 100 } });

            Dictionary<string, float[]> tensors = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(2f, tensors["curr_session_iap_converted_prior"][0], 0.001f);
            Assert.AreEqual(4f, tensors["curr_session_soft_currency_spend_prior"][0], 0.001f);
            Assert.AreEqual(2, _manager.LocalIapConvertedCount);
            Assert.AreEqual(4, _manager.LocalSoftCurrencySpendCount);
        }

        [UnityTest]
        public IEnumerator PurchaseLocalMetrics_PreservedUnder300sPause_AndResetOver300sInactivity()
        {
            SeedActiveSession();
            _manager.AutoTrackAppLifecycle = true;
            _networking.MetricsTransportOverride = (uri, token, done) =>
            {
                done(true, "{\"data\":{\"metrics\":{\"prior_iap_converted_count\":6,\"prior_soft_currency_earn_count\":24}}}");
                return EmptyRoutine();
            };

            _manager.StartTelemetry();

            _mockUtcNow = _mockUtcNow.AddSeconds(20);
            _manager.SendOutcomeEvent("in_app_purchase", NX10Manager.Outcome.Converted);
            _manager.SendEvent("virtual_currency_spent", new Dictionary<string, object> { { "currency", "coins" } });
            _manager.SendEvent("virtual_currency_spent", new Dictionary<string, object> { { "currency", "chips" } });

            // Pause <= 300s: preserved
            InvokeLifecycleMethod(_manager, "OnApplicationPause", true);
            _mockUtcNow = _mockUtcNow.AddSeconds(120);
            InvokeLifecycleMethod(_manager, "OnApplicationPause", false);

            Dictionary<string, float[]> afterShortPause = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(1f, afterShortPause["curr_session_iap_converted_prior"][0], 0.001f);
            Assert.AreEqual(2f, afterShortPause["curr_session_soft_currency_spend_prior"][0], 0.001f);

            // Pause > 300s: reset local purchase counters and apply refreshed cloud purchase metrics
            InvokeLifecycleMethod(_manager, "OnApplicationPause", true);
            _mockUtcNow = _mockUtcNow.AddSeconds(300.1);
            InvokeLifecycleMethod(_manager, "OnApplicationPause", false);
            yield return null;

            Dictionary<string, float[]> afterLongPause = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(0f, afterLongPause["curr_session_iap_converted_prior"][0], 0.001f);
            Assert.AreEqual(0f, afterLongPause["curr_session_soft_currency_spend_prior"][0], 0.001f);
            Assert.AreEqual(6f, afterLongPause["prior_iap_converted_count"][0], 0.001f);
            Assert.AreEqual(24f, afterLongPause["prior_soft_currency_earn_count"][0], 0.001f);
        }

        [Test]
        public void DynamicCloudMetricPassthrough_ResolvesSnakeAndKebabMetrics_AndDefaultsMissingRequiredToZero()
        {
            SeedActiveSession(new Dictionary<string, float>
            {
                { "interstitial-ad-count", 10f },
                { "prior_iap_converted_count", 3f },
                { "prior-soft-currency-earn-count", 42f },
                { "historical-median-max-part-seconds", 125.5f }
            });

            Dictionary<string, float[]> allTensors = _inference.CaptureTensorArraysForTesting();
            Assert.AreEqual(10f, allTensors["prior_interstitial_count"][0], 0.001f);
            Assert.IsFalse(allTensors.ContainsKey("interstitial_ad_count"), "Legacy aliased cloud keys should not be duplicated");
            Assert.AreEqual(3f, allTensors["prior_iap_converted_count"][0], 0.001f);
            Assert.AreEqual(42f, allTensors["prior_soft_currency_earn_count"][0], 0.001f);
            Assert.AreEqual(125.5f, allTensors["historical_median_max_part_seconds"][0], 0.001f);

            var purchaseModelInputs = new HashSet<string>(StringComparer.Ordinal)
            {
                "curr_session_iap_converted_prior",
                "curr_session_soft_currency_spend_prior",
                "prior_iap_converted_count",
                "prior_soft_currency_earn_count",
                "unseeded_cloud_metric"
            };

            Dictionary<string, float[]> filtered = _inference.CaptureTensorArraysForTesting(0.0, purchaseModelInputs);
            Assert.AreEqual(5, filtered.Count);
            Assert.AreEqual(3f, filtered["prior_iap_converted_count"][0], 0.001f);
            Assert.AreEqual(42f, filtered["prior_soft_currency_earn_count"][0], 0.001f);
            Assert.AreEqual(0f, filtered["unseeded_cloud_metric"][0], 0.001f);
        }
    }
}
