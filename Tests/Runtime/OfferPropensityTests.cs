using System;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace NX10.Tests
{
    public class OfferPropensityTests
    {
        private struct SdkTestRig : IDisposable
        {
            public GameObject Root;
            public NX10Manager Manager;
            public NX10TelemetryManager Telemetry;
            public NX10InferenceManager Inference;

            public void Dispose()
            {
                if (Root != null)
                {
                    InvokeLifecycle(Inference, "OnDestroy");
                    InvokeLifecycle(Telemetry, "OnDisable");
                    InvokeLifecycle(Telemetry, "OnDestroy");
                    UnityEngine.Object.DestroyImmediate(Root);
                }
            }
        }

        private static SdkTestRig CreateSdkRig(string name)
        {
            var root = new GameObject(name);

            var netGo = new GameObject("NX10NetworkingManager");
            netGo.transform.SetParent(root.transform);
            netGo.AddComponent<NX10NetworkingManager>();

            var telGo = new GameObject("NX10TelemetryManager");
            telGo.transform.SetParent(root.transform);
            telGo.AddComponent<NativeGyro>();
            telGo.AddComponent<NativeScale>();
            telGo.AddComponent<NativeAccelerometer>();
            telGo.AddComponent<NativeMagnetometer>();
            telGo.AddComponent<NativeTouch>();
            var telemetry = telGo.AddComponent<NX10TelemetryManager>();

            var attrGo = new GameObject("NX10AttributesManager");
            attrGo.transform.SetParent(root.transform);
            attrGo.AddComponent<NX10AttributesManager>();

            var infGo = new GameObject("NX10InferenceManager");
            infGo.transform.SetParent(root.transform);
            var inference = infGo.AddComponent<NX10InferenceManager>();

            var manager = root.AddComponent<NX10Manager>();

            InvokeLifecycle(telemetry, "Awake");
            InvokeLifecycle(telemetry, "OnEnable");
            InvokeLifecycle(inference, "Awake");
            InvokeLifecycle(manager, "Awake");

            return new SdkTestRig
            {
                Root = root,
                Manager = manager,
                Telemetry = telemetry,
                Inference = inference
            };
        }

        [Test]
        public void SessionStartResponse_DeserializesPurchasePropensityModelAndThreshold()
        {
            const string json = @"{
                ""data"": {
                    ""token"": ""jwt-ertugrul"",
                    ""models"": {
                        ""purchasePropensity"": [
                            {
                                ""name"": ""legend-of-ertugrul-purchase-propensity"",
                                ""version"": ""1"",
                                ""downloadUrl"": ""https://storage.googleapis.com/models/ertugrul_full_b.onnx"",
                                ""arguments"": [],
                                ""model-threshold"": 0.42
                            }
                        ]
                    },
                    ""metrics"": {
                        ""prior-iap-converted-count"": 0,
                        ""prior-soft-currency-earn-count"": 15
                    }
                }
            }";

            SessionStartResponse parsed = JsonConvert.DeserializeObject<SessionStartResponse>(json);

            Assert.IsNotNull(parsed?.data?.models?.purchasePropensity);
            Assert.AreEqual(1, parsed.data.models.purchasePropensity.Count);
            Assert.AreEqual("legend-of-ertugrul-purchase-propensity", parsed.data.models.purchasePropensity[0].name);
            Assert.AreEqual("https://storage.googleapis.com/models/ertugrul_full_b.onnx", parsed.data.models.purchasePropensity[0].downloadUrl);
            Assert.AreEqual(0.42f, parsed.data.models.purchasePropensity[0].modelThreshold.Value, 1e-4f);
        }

        [Test]
        public void ResolveModel_FallsBackToPurchasePropensityWhenAdPropensityEmpty_AndPrefersAdPropensityWhenBothPresent()
        {
            var purchaseModel = new ModelDefinition
            {
                name = "legend-of-ertugrul-purchase-propensity",
                version = "1",
                downloadUrl = "https://example.com/ertugrul.onnx",
                modelThreshold = 0.42f
            };
            var adModel = new ModelDefinition
            {
                name = "blackjack-ad-propensity",
                version = "1",
                downloadUrl = "https://example.com/blackjack.onnx",
                modelThreshold = 0.70f
            };

            Assert.AreSame(purchaseModel, NX10SDKSession.ResolveModel(null, new[] { purchaseModel }));
            Assert.AreSame(adModel, NX10SDKSession.ResolveModel(new[] { adModel }, new[] { purchaseModel }));
            Assert.AreSame(
                purchaseModel,
                NX10SDKSession.ResolveModel(new[] { adModel }, new[] { purchaseModel }, "legend-of-ertugrul-purchase-propensity", "1"));
        }

        [Test]
        public void BuildInputTensors_EmitsFullBTouchKinematicsAndEconomyTensors_WhenRequestedByModel()
        {
            var mockNow = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            NX10SystemClock.SetUtcNowForTesting(() => mockNow);

            using (SdkTestRig rig = CreateSdkRig("NX10_OfferTensorTestRig"))
            {
                try
                {
                    var tracker = new NX10TouchKinematicsTracker();
                    double[] durs = { 100.0, 200.0, 300.0, 400.0, 500.0 };
                    double[] rads = { 2.0, 3.0, 4.0, 5.0, 6.0 };
                    for (int i = 0; i < durs.Length; i++)
                    {
                        DateTime st = mockNow.AddSeconds(-300 + i * 10);
                        tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"b{i}", "down", rads[i]) }, st);
                        tracker.ProcessTouchPoll(new[] { new NX10TouchSampleInput($"b{i}", "up", rads[i]) }, st.AddMilliseconds(durs[i]));
                    }
                    tracker.AdvanceActiveTime(180.0);
                    rig.Telemetry.SetTouchKinematicsForTesting(tracker);

                    var session = new NX10SDKSession();
                    session.Initialize(new SessionStartData
                    {
                        token = "test-jwt",
                        models = new InferenceModels
                        {
                            purchasePropensity = new List<ModelDefinition>
                            {
                                new ModelDefinition
                                {
                                    name = "legend-of-ertugrul-purchase-propensity",
                                    version = "1",
                                    downloadUrl = "https://example.com/ertugrul_full_b.onnx",
                                    modelThreshold = 0.42f
                                }
                            }
                        },
                        metrics = new Dictionary<string, float>
                        {
                            { "prior-iap-converted-count", 0f },
                            { "prior-soft-currency-earn-count", 25f }
                        }
                    });
                    rig.Manager.SetSessionInitializedForTesting(session);

                    Assert.AreEqual("https://example.com/ertugrul_full_b.onnx", session.GetAdPropensityUrl());
                    Assert.AreEqual(0.42f, session.GetModelThreshold(), 1e-4f);

                    rig.Manager.SendEvent("virtual_currency_spent", new Dictionary<string, object> { { "currency", "silver" } });
                    rig.Manager.SendEvent("virtual_currency_spent", new Dictionary<string, object> { { "currency", "silver" } });
                    rig.Telemetry.RecordTouchKinematicsPoll(
                        new List<NativeTouch.TouchObject> { new NativeTouch.TouchObject { touchId = "t1", touchType = "down", touchRadius = 2.0 } },
                        mockNow.AddMilliseconds(-100));
                    rig.Telemetry.RecordTouchKinematicsPoll(
                        new List<NativeTouch.TouchObject> { new NativeTouch.TouchObject { touchId = "t1", touchType = "up", touchRadius = 2.0 } },
                        mockNow);

                    var fullBInputs = new HashSet<string>(StringComparer.Ordinal)
                    {
                        "prior_iap_converted_count",
                        "curr_session_iap_converted_prior",
                        "prior_soft_currency_earn_count",
                        "curr_session_soft_currency_spend_prior",
                        "touch_ema_10s",
                        "z_dur_ema_15s",
                        "has_z_dur_ema_15s",
                        "z_rad_ema_15s",
                        "has_z_rad_ema_15s"
                    };

                    Dictionary<string, float[]> tensors = rig.Inference.CaptureTensorArraysForTesting(0.0, fullBInputs);
                    Assert.AreEqual(9, tensors.Count);
                    Assert.AreEqual(0f, tensors["prior_iap_converted_count"][0], 1e-4f);
                    Assert.AreEqual(0f, tensors["curr_session_iap_converted_prior"][0], 1e-4f);
                    Assert.AreEqual(25f, tensors["prior_soft_currency_earn_count"][0], 1e-4f);
                    Assert.AreEqual(2f, tensors["curr_session_soft_currency_spend_prior"][0], 1e-4f);
                    Assert.AreEqual(1.0f, tensors["touch_ema_10s"][0], 1e-4f);
                    Assert.AreEqual(1.0f, tensors["has_z_dur_ema_15s"][0], 1e-4f);
                    Assert.AreEqual(-1.264911f, tensors["z_dur_ema_15s"][0], 1e-4f);
                    Assert.AreEqual(1.0f, tensors["has_z_rad_ema_15s"][0], 1e-4f);
                    Assert.AreEqual(-1.264911f, tensors["z_rad_ema_15s"][0], 1e-4f);
                }
                finally
                {
                    NX10SystemClock.SetUtcNowForTesting(null);
                }
            }
        }

        [Test]
        public void EvaluateOfferDecision_EnforcesGate0ForPriorBuyers_AndAppliesThresholdForNonPayers()
        {
            Assert.IsTrue(NX10Manager.IsPriorBuyerForOfferGate(1f, 0, false));
            Assert.IsFalse(NX10Manager.EvaluateOfferDecision(1f, 0, false, new[] { 0.99f }, 0.40f));

            Assert.IsTrue(NX10Manager.IsPriorBuyerForOfferGate(0f, 1, false));
            Assert.IsFalse(NX10Manager.EvaluateOfferDecision(0f, 1, false, new[] { 0.99f }, 0.40f));

            Assert.IsTrue(NX10Manager.IsPriorBuyerForOfferGate(0f, 0, true));
            Assert.IsFalse(NX10Manager.EvaluateOfferDecision(0f, 0, true, new[] { 0.99f }, 0.40f));

            Assert.IsFalse(NX10Manager.IsPriorBuyerForOfferGate(0f, 0, false));
            Assert.IsFalse(NX10Manager.EvaluateOfferDecision(0f, 0, false, new[] { 0.399f }, 0.40f));
            Assert.IsTrue(NX10Manager.EvaluateOfferDecision(0f, 0, false, new[] { 0.400f }, 0.40f));
            Assert.IsTrue(NX10Manager.EvaluateOfferDecision(0f, 0, false, new[] { 0.85f }, 0.40f));

            Assert.IsFalse(NX10Manager.EvaluateOfferDecision(0f, 0, false, null, 0.40f));
            Assert.IsFalse(NX10Manager.EvaluateOfferDecision(0f, 0, false, Array.Empty<float>(), 0.40f));
        }

        [Test]
        public void ShouldShowOffer_ShortCircuitsFalse_ForCloudAndSessionPriorBuyers()
        {
            var mockNow = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            NX10SystemClock.SetUtcNowForTesting(() => mockNow);

            using (SdkTestRig rig = CreateSdkRig("NX10_OfferGate0TestRig"))
            {
                try
                {
                    rig.Telemetry.SetTouchKinematicsForTesting(new NX10TouchKinematicsTracker());

                    var cloudBuyerSession = new NX10SDKSession();
                    cloudBuyerSession.Initialize(new SessionStartData
                    {
                        token = "test-jwt",
                        metrics = new Dictionary<string, float> { { "prior-iap-converted-count", 2f } }
                    });
                    rig.Manager.SetSessionInitializedForTesting(cloudBuyerSession);

                    bool? callbackResult = null;
                    float[] callbackProbs = new[] { 1f };
                    rig.Manager.ShouldShowOffer((show, probs) =>
                    {
                        callbackResult = show;
                        callbackProbs = probs;
                    });

                    Assert.AreEqual(false, callbackResult);
                    Assert.IsNull(callbackProbs);

                    var nonPayerSession = new NX10SDKSession();
                    nonPayerSession.Initialize(new SessionStartData
                    {
                        token = "test-jwt-2",
                        metrics = new Dictionary<string, float> { { "prior-iap-converted-count", 0f } }
                    });
                    rig.Manager.SetSessionInitializedForTesting(nonPayerSession);
                    rig.Manager.SendOutcomeEvent("in_app_purchase", NX10Manager.Outcome.Converted);

                    rig.Telemetry.ResetDeploymentSessionFeatures();
                    Assert.AreEqual(0, rig.Manager.LocalIapConvertedCount);
                    Assert.IsTrue(rig.Telemetry.HasConvertedIapInAppSession);

                    callbackResult = null;
                    callbackProbs = new[] { 1f };
                    rig.Manager.ShouldShowOffer((show, probs) =>
                    {
                        callbackResult = show;
                        callbackProbs = probs;
                    });

                    Assert.AreEqual(false, callbackResult);
                    Assert.IsNull(callbackProbs);
                }
                finally
                {
                    NX10SystemClock.SetUtcNowForTesting(null);
                }
            }
        }

        private static void InvokeLifecycle(object target, string methodName, params object[] args)
        {
            if (target == null) return;
            MethodInfo mi = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            mi?.Invoke(target, args);
        }
    }
}
