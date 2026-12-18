using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace NX10
{
    public class NX10Manager : MonoBehaviour
    {
        private const string priorIapConvertedCountKebabKey = "prior-iap-converted-count";
        private const string priorIapConvertedCountSnakeKey = "prior_iap_converted_count";

        private static NX10Manager _instance;

        public static NX10Manager Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = UnityEngine.Object.FindAnyObjectByType<NX10Manager>();

                    if (_instance == null)
                    {
                        GameObject sdkObject = Resources.Load<GameObject>("NX10_Manager");
                        GameObject instanceObject = UnityEngine.Object.Instantiate(sdkObject);

                        instanceObject.hideFlags = HideFlags.HideInHierarchy;
                        DontDestroyOnLoad(instanceObject);

                        _instance = instanceObject.GetComponent<NX10Manager>();
                    }
                }
                return _instance;
            }
        }

        private NX10NetworkingManager networkingManager;
        private NX10TelemetryManager telemetryManager;
        private NX10AttributesManager attributesManager;
        private NX10InferenceManager inferenceManager;

        private NX10EventsApi _eventsApi;
        private NX10AttributesApi _attributesApi;
        private bool _isAppBackgrounded;
        private bool _hasSentAppQuit;

        private NX10EventsApi EventsInternal => _eventsApi ?? (_eventsApi = new NX10EventsApi(this));
        private NX10AttributesApi AttributesInternal => _attributesApi ?? (_attributesApi = new NX10AttributesApi(this));

        /// <summary>
        /// Controls whether app_quit, app_backgrounded, and app_foregrounded are fired automatically.
        /// Initialized from <see cref="NX10RuntimeConfig.AutoTrackAppLifecycle"/>.
        /// </summary>
        public bool AutoTrackAppLifecycle { get; set; } = true;

        public bool Initialised { get; private set; }
        private bool SessionExpired { get; set; }

        public bool IsSessionValid
        {
            get
            {
                return Initialised && !SessionExpired;
            }
        }

        public NX10SDKSession CurrentSession => networkingManager != null ? networkingManager.CurrentSession : null;
        public bool IsModelReady => inferenceManager != null && inferenceManager.IsReady;
        public ModelDefinition ActiveAdPropensityModel =>
            CurrentSession != null && inferenceManager != null
                ? CurrentSession.PeekAdPropensityModel(inferenceManager.ModelNameOverride, inferenceManager.ModelVersionOverride)
                : null;
        public bool IsRefreshingMetrics => networkingManager != null && networkingManager.IsRefreshingMetrics;
        public int LocalEventAddCount =>
            telemetryManager?.CurrentInferenceWindow != null
                ? telemetryManager.CurrentInferenceWindow.eventAddCount
                : (telemetryManager != null ? telemetryManager.SessionEventAddCount : 0);
        public int LocalRecent60sEventAddCount =>
            inferenceManager != null
                ? inferenceManager.ComputeRecent60sEventAddCount(NX10SystemClock.UtcNow)
                : (telemetryManager != null ? telemetryManager.GetRecentEventAddCount(NX10SystemClock.UtcNow) : 0);
        public int LocalIapConvertedCount =>
            telemetryManager != null ? telemetryManager.SessionIapConvertedCount : 0;
        public int LocalSoftCurrencySpendCount =>
            telemetryManager != null ? telemetryManager.SessionSoftCurrencySpendCount : 0;
        public float LocalIsIos =>
            inferenceManager != null ? inferenceManager.GetIsIosValue() : 0f;
        public DateTime? LastInterstitialUtc =>
            telemetryManager?.CurrentInferenceWindow != null
                ? telemetryManager.CurrentInferenceWindow.timeOfLastInterstitial
                : telemetryManager?.TimeOfLastInterstitial;
        public DateTime? DeploymentSessionStartTimeUtc =>
            inferenceManager != null ? (DateTime?)inferenceManager.DeploymentSessionStartTimeUtc : null;
        public IReadOnlyList<NX10InferenceInputSummary> LastUsedInferenceInputs =>
            inferenceManager != null
                ? inferenceManager.LastUsedInputs
                : Array.Empty<NX10InferenceInputSummary>();

        protected void Awake()
        {
            if (_instance == null)
            {
                _instance = this;
            }

            networkingManager = GetComponentInChildren<NX10NetworkingManager>();
            telemetryManager = GetComponentInChildren<NX10TelemetryManager>();
            attributesManager = GetComponentInChildren<NX10AttributesManager>();
            inferenceManager = GetComponentInChildren<NX10InferenceManager>();

            if (telemetryManager != null)
            {
                telemetryManager.SetPauseManagedExternally(true);
                telemetryManager.sendTelemetryDataRequest += SendTelemetryData;
                telemetryManager.onInactivityThresholdExceeded += HandleDeploymentSessionInactivityExceeded;
            }

            if (attributesManager != null)
            {
                attributesManager.sendAttributesRequest += SendAttributeRequest;
            }

            AutoTrackAppLifecycle = NX10RuntimeConfig.AutoTrackAppLifecycle;

            inferenceManager?.Initialise(telemetryManager, networkingManager);
        }

        private void OnApplicationPause(bool pauseStatus)
        {
            if (pauseStatus)
            {
                if (!_isAppBackgrounded)
                {
                    _isAppBackgrounded = true;
                    networkingManager?.SetMetricsRefreshPaused(true);

                    if (AutoTrackAppLifecycle && IsSessionValid)
                    {
                        EventsInternal.AppBackgrounded();
                    }

                    telemetryManager?.HandleApplicationPause(true);
                }
            }
            else
            {
                if (_isAppBackgrounded)
                {
                    _isAppBackgrounded = false;
                    networkingManager?.SetMetricsRefreshPaused(false);

                    if (IsSessionValid)
                    {
                        CheckAndRefreshMacroFeaturesIfInactive();
                    }

                    telemetryManager?.HandleApplicationPause(false);

                    if (AutoTrackAppLifecycle && IsSessionValid)
                    {
                        EventsInternal.AppForegrounded();
                    }
                }
            }
        }

        internal bool CheckAndRefreshMacroFeaturesIfInactive()
        {
            if (!IsSessionValid || telemetryManager == null || !telemetryManager.HasExceededInactivityThreshold())
            {
                return false;
            }

            HandleDeploymentSessionInactivityExceeded();
            return true;
        }

        private void HandleDeploymentSessionInactivityExceeded()
        {
            telemetryManager?.ResetDeploymentSessionFeatures();
            inferenceManager?.OnDeploymentSessionRestarted();

            if (IsSessionValid && networkingManager != null)
            {
                networkingManager.RefreshMetrics(() => IsSessionValid);
            }
        }

        private void OnApplicationQuit()
        {
            if (_hasSentAppQuit)
                return;

            _hasSentAppQuit = true;

            if (AutoTrackAppLifecycle && IsSessionValid)
            {
                EventsInternal.AppQuit();
            }
        }

        public string GetCurrentTimestamp()
        {
            return NX10SystemClock.UtcNow
                .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }

        internal void SetSessionInitializedForTesting(NX10SDKSession session)
        {
            networkingManager?.SetSessionForTesting(session);
            Initialised = session != null;
            SessionExpired = false;
            telemetryManager?.OnSessionStarted();
            inferenceManager?.OnSessionStarted();
        }

        private void SendAttributeRequest(Dictionary<string, object> attributes)
        {
            networkingManager.SendAttributes(attributes);
        }

        public void StartSession(Dictionary<string, object> metaData = null, Action<bool> startSuccess = null)
        {
            if (metaData == null)
                metaData = new Dictionary<string, object>();

            UserIdentifiers identifiers = new UserIdentifiers
            {
                deviceId = SystemInfo.deviceUniqueIdentifier,
                email = string.Empty,
                phoneNumber = string.Empty,
            };

            AppProvidedData appProvided = new AppProvidedData
            {
                metaData = metaData,
                applicationVersion = Application.version,
                buildNumber = Application.buildGUID
            };

            SessionConfig sessionConfig = new SessionConfig
            {
                Identifiers = identifiers,
                AppProvidedData = appProvided
            };

            networkingManager.StartSession(sessionConfig, (sessionStartSuccess) =>
            {
                Initialised = sessionStartSuccess;
                SessionExpired = false;

                if (sessionStartSuccess && networkingManager.CurrentSession != null)
                {
                    NX10SDKSession session = networkingManager.CurrentSession;
                    telemetryManager.OnSessionStarted();
                    inferenceManager.OnSessionStarted();
                    telemetryManager.SetTelemetryVariables(session.gyroFrequencyHz, session.accelFrequencyHz,
                        session.touchFrequencyHz, session.magnetometerFrequencyHz, session.screenBrightnessDelta,
                        session.acquisitionWindowSize, session.telemetryCompression, session.dpi);

                    string modelUrl = session.GetAdPropensityUrl(inferenceManager.ModelNameOverride, inferenceManager.ModelVersionOverride);
                    Debug.Log(modelUrl);
                    if (!string.IsNullOrWhiteSpace(modelUrl))
                    {
                        _ = inferenceManager.InitializeModelAsync(modelUrl);
                    }
                }

                startSuccess?.Invoke(sessionStartSuccess);
            });
        }

        [Obsolete("Start Session now should only take metadata and a success action", false)]
        public void StartSession(string input1 = null, string input2 = null, Dictionary<string, object> metaData = null, Action<bool> startSuccess = null)
        {
            if (metaData == null)
                metaData = new Dictionary<string, object>();

            UserIdentifiers identifiers = new UserIdentifiers
            {
                deviceId = SystemInfo.deviceUniqueIdentifier,
                email = string.Empty,
                phoneNumber = string.Empty,
            };

            AppProvidedData appProvided = new AppProvidedData
            {
                metaData = metaData,
                applicationVersion = Application.version,
                buildNumber = Application.buildGUID
            };

            SessionConfig sessionConfig = new SessionConfig
            {
                Identifiers = identifiers,
                AppProvidedData = appProvided
            };

            networkingManager.StartSession(sessionConfig, (sessionStartSuccess) =>
            {
                Initialised = sessionStartSuccess;
                SessionExpired = false;

                if (sessionStartSuccess && networkingManager.CurrentSession != null)
                {
                    NX10SDKSession session = networkingManager.CurrentSession;
                    telemetryManager.OnSessionStarted();
                    inferenceManager.OnSessionStarted();
                    telemetryManager.SetTelemetryVariables(session.gyroFrequencyHz, session.accelFrequencyHz,
                        session.touchFrequencyHz, session.magnetometerFrequencyHz, session.screenBrightnessDelta,
                        session.acquisitionWindowSize, session.telemetryCompression, session.dpi);

                    string modelUrl = session.GetAdPropensityUrl(inferenceManager.ModelNameOverride, inferenceManager.ModelVersionOverride);
                    if (!string.IsNullOrWhiteSpace(modelUrl))
                    {
                        _ = inferenceManager.InitializeModelAsync(modelUrl);
                    }
                }

                startSuccess?.Invoke(sessionStartSuccess);
            });
        }

        public void ShouldShowAd(Action<bool, float[]> shouldShowAd)
        {
            if (!IsSessionValid || networkingManager.CurrentSession == null)
            {
                inferenceManager?.ClearLastUsedInputs();
                shouldShowAd?.Invoke(false, null);
                return;
            }

            CheckAndRefreshMacroFeaturesIfInactive();

            inferenceManager.RunInference((result =>
            {
                float threshold = networkingManager.CurrentSession.GetModelThreshold(
                    inferenceManager.ModelNameOverride,
                    inferenceManager.ModelVersionOverride);
                bool shouldShow = (result != null && result.Length > 0 && result[0] >= threshold);
                shouldShowAd?.Invoke(shouldShow, result); 
            }));
        }

        internal static bool IsPriorBuyerForOfferGate(
            float priorCloudIapCount,
            int sessionIapCount,
            bool hasConvertedIapInAppSession)
        {
            return priorCloudIapCount > 0f || sessionIapCount > 0 || hasConvertedIapInAppSession;
        }

        internal static bool EvaluateOfferDecision(
            float priorCloudIapCount,
            int sessionIapCount,
            bool hasConvertedIapInAppSession,
            float[] modelOutput,
            float threshold)
        {
            if (IsPriorBuyerForOfferGate(priorCloudIapCount, sessionIapCount, hasConvertedIapInAppSession))
            {
                return false;
            }

            return modelOutput != null && modelOutput.Length > 0 && modelOutput[0] >= threshold;
        }

        private bool IsCurrentUserPriorBuyer(NX10SDKSession session)
        {
            float priorCloudIap = 0f;
            if (session != null &&
                !session.TryGetMetric(priorIapConvertedCountKebabKey, out priorCloudIap))
            {
                session.TryGetMetric(priorIapConvertedCountSnakeKey, out priorCloudIap);
            }

            bool hasAppSessionIap = telemetryManager != null && telemetryManager.HasConvertedIapInAppSession;
            return IsPriorBuyerForOfferGate(priorCloudIap, LocalIapConvertedCount, hasAppSessionIap);
        }

        public void ShouldShowOffer(Action<bool, float[]> shouldShowOffer)
        {
            if (!IsSessionValid || networkingManager.CurrentSession == null)
            {
                inferenceManager?.ClearLastUsedInputs();
                shouldShowOffer?.Invoke(false, null);
                return;
            }

            CheckAndRefreshMacroFeaturesIfInactive();

            if (IsCurrentUserPriorBuyer(networkingManager.CurrentSession))
            {
                inferenceManager?.ClearLastUsedInputs();
                shouldShowOffer?.Invoke(false, null);
                return;
            }

            inferenceManager.RunInference((result =>
            {
                NX10SDKSession activeSession = networkingManager != null ? networkingManager.CurrentSession : null;
                if (IsCurrentUserPriorBuyer(activeSession))
                {
                    inferenceManager?.ClearLastUsedInputs();
                    shouldShowOffer?.Invoke(false, null);
                    return;
                }

                float threshold = activeSession != null
                    ? activeSession.GetModelThreshold(
                        inferenceManager.ModelNameOverride,
                        inferenceManager.ModelVersionOverride)
                    : 0f;

                bool shouldShow = EvaluateOfferDecision(0f, 0, false, result, threshold);
                shouldShowOffer?.Invoke(shouldShow, result);
            }));
        }

        public void StopSession()
        {
            SessionExpired = true;
            networkingManager?.CancelMetricsRefresh();
            StopTelemetry();
        }

        public void PersonalDataRequested(bool dryRun, System.Action<bool, string> completedAction)
        {
            string timeStamp = GetCurrentTimestamp();
            networkingManager.PersonalDataRequested(dryRun, timeStamp, completedAction);
        }

        public void PersonalDataDeletionRequested(bool dryRun, System.Action<bool> completedAction)
        {
            string timeStamp = GetCurrentTimestamp();
            networkingManager.PersonalDataDeletionRequested(dryRun, timeStamp, completedAction);
        }

        public void SendEvent(string eventName, Dictionary<string, object> eventData = null)
        {
            string timeStamp = GetCurrentTimestamp();
            networkingManager.SendEvent(eventName, timeStamp, null, eventData);

            if (IsSessionValid)
            {
                telemetryManager.RecordEvent(eventName, eventData);
            }
        }

        public enum Outcome
        {
            Converted,
            UnConverted
        }

        public void SendOutcomeEvent(string eventName, Outcome outcome, Dictionary<string, object> eventData = null)
        {
            string timeStamp = GetCurrentTimestamp();
            string outcomeValue = outcome.ToString();
            networkingManager.SendEvent(eventName, timeStamp, outcomeValue, eventData);

            if (IsSessionValid)
            {
                telemetryManager.RecordEvent(eventName, eventData, outcomeValue);
            }
        }

        public void SetAttributes(Dictionary<string, object> attributes)
        {
            attributesManager.SetAttributes(attributes);

            if (IsSessionValid && attributes != null)
            {
                telemetryManager.RecordAttributes(attributes.Keys);
            }
        }

        public void SetAttribute(string attributeKey, object attributeValue)
        {
            attributesManager.SetAttribute(attributeKey, attributeValue, true);

            if (IsSessionValid)
            {
                telemetryManager.RecordAttribute(attributeKey);
            }
        }

        public void RemoveAttribute(string attributeKey)
        {
            attributesManager.RemoveAttribute(attributeKey);
        }

        public void ClearAttributes()
        {
            attributesManager.ClearAttributes();
        }

        #region Strongly-Typed Attributes

        /// <summary>
        /// Updates multiple standard attributes at once and dispatches a single network payload.
        /// </summary>
        public void SetAttributes(Action<NX10AttributesBatchBuilder> configure) => AttributesInternal.Batch(configure);

        public void SetView(NX10View view) => AttributesInternal.SetView(view);

        public void SetBannerAdVisible(bool visible) => AttributesInternal.SetBannerAdVisible(visible);

        public void SetInterstitialAdRateSeconds(int seconds) => AttributesInternal.SetInterstitialAdRateSeconds(seconds);

        public void SetNoAds(bool noAds) => AttributesInternal.SetNoAds(noAds);

        public void SetInTutorial(bool inTutorial) => AttributesInternal.SetInTutorial(inTutorial);

        public void SetTotalActiveSaveSlots(int totalActiveSaveSlots) => AttributesInternal.SetTotalActiveSaveSlots(totalActiveSaveSlots);

        public void SetCurrentSaveSlot(string currentSaveSlot) => AttributesInternal.SetCurrentSaveSlot(currentSaveSlot);

        public void SetSaveSlots(string currentSaveSlot, int totalActiveSaveSlots) => AttributesInternal.SetSaveSlots(currentSaveSlot, totalActiveSaveSlots);

        #endregion

        #region Strongly-Typed Events

        /// <summary>
        /// Sends "ad_started" for a banner ad (omitting ads_in_set and ad_number) and returns a handle to call <see cref="NX10AdHandle.Finish"/>.
        /// </summary>
        public NX10AdHandle StartBannerAd(string customId = null) => EventsInternal.StartBannerAd(customId);

        /// <summary>
        /// Sends "ad_started" for a non-banner ad (interstitial, rewarded, app_start, or custom) and returns a handle to call <see cref="NX10AdHandle.Finish"/>.
        /// </summary>
        public NX10AdHandle StartAd(NX10AdSetType type, int adsInSet = 1, int adNumber = 1, string groupId = null) =>
            EventsInternal.StartAd(type, adsInSet, adNumber, groupId);

        /// <summary>
        /// Sends "rewarded_offer_shown" and returns a handle to call <see cref="NX10OfferHandle.Hide"/> when dismissed, expired, or navigated away.
        /// </summary>
        public NX10OfferHandle ShowRewardedOffer(NX10OfferType type, int amount, NX10OfferTrigger trigger, string customId = null) =>
            EventsInternal.ShowRewardedOffer(type, amount, trigger, customId);

        public void SendBannerAdStarted(string id) => EventsInternal.SendBannerAdStarted(id);

        public void SendBannerAdFinished(string id) => EventsInternal.SendBannerAdFinished(id);

        public void SendAdStarted(string id, NX10AdSetType type, int adsInSet, int adNumber) =>
            EventsInternal.SendAdStarted(id, type, adsInSet, adNumber);

        public void SendAdFinished(string id, NX10AdSetType type, int adsInSet, int adNumber) =>
            EventsInternal.SendAdFinished(id, type, adsInSet, adNumber);

        public void SendRewardedOfferShown(string id, NX10OfferType type, int amount, NX10OfferTrigger trigger) =>
            EventsInternal.SendRewardedOfferShown(id, type, amount, trigger);

        public void SendRewardedOfferHidden(string id, NX10OfferType type, int amount, NX10OfferTrigger trigger, NX10OfferHideReason reason) =>
            EventsInternal.SendRewardedOfferHidden(id, type, amount, trigger, reason);

        public void SendAppQuit() => EventsInternal.AppQuit();

        public void SendAppBackgrounded() => EventsInternal.AppBackgrounded();

        public void SendAppForegrounded() => EventsInternal.AppForegrounded();

        #endregion

        public void StartTelemetry()
        {
            if (IsSessionValid)
            {
                CheckAndRefreshMacroFeaturesIfInactive();
            }

            telemetryManager.SetTelemetryCollection(true);
        }

        public void StopTelemetry()
        {
            telemetryManager.SetTelemetryCollection(false);
        }

        private void SendTelemetryData(string windowStartTimestamp, double windowEndOffset, List<IInputEvent> inputEvents)
        {
            networkingManager.SendTelemetryData(windowStartTimestamp, windowEndOffset, inputEvents);
        }
    }
}

