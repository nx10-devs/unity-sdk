using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace NX10Legacy
{
    public readonly struct NX10TouchSampleInput
    {
        public string TouchId { get; }
        public string TouchType { get; }
        public double TouchRadiusMm { get; }

        public NX10TouchSampleInput(string touchId, string touchType, double touchRadiusMm)
        {
            TouchId = touchId;
            TouchType = touchType;
            TouchRadiusMm = touchRadiusMm;
        }
    }

    public readonly struct NX10TouchKinematicsSnapshot
    {
        public float TouchEma10s { get; }
        public float ZDurEma15s { get; }
        public float HasZDurEma15s { get; }
        public float ZRadEma15s { get; }
        public float HasZRadEma15s { get; }

        public NX10TouchKinematicsSnapshot(
            float touchEma10s,
            float zDurEma15s,
            float hasZDurEma15s,
            float zRadEma15s,
            float hasZRadEma15s)
        {
            TouchEma10s = touchEma10s;
            ZDurEma15s = zDurEma15s;
            HasZDurEma15s = hasZDurEma15s;
            ZRadEma15s = zRadEma15s;
            HasZRadEma15s = hasZRadEma15s;
        }
    }

    public class NX10TouchKinematicsTracker
    {
        public const double ActivityTauSeconds = 10.0;
        public const double KinematicsTauSeconds = 15.0;
        public const double BaselineDurationSeconds = 180.0;
        public const double MinGestureDurationMs = 16.0;
        public const double MaxGestureDurationMs = 10000.0;
        public const double MaxEmaStaleSeconds = 180.0;
        public const int MinBaselineSamples = 5;
        public const double MinBaselineSdThreshold = 1e-5;
        public const float ZScoreClip = 6.0f;

        private struct ActiveGesture
        {
            public DateTime StartUtc;
            public double RadiusSum;
            public int RadiusCount;
        }

        private struct KinematicsChannel
        {
            public double EmaNum;
            public double EmaDen;
            public DateTime? LastSampleUtc;

            public int BaselineCount;
            public double BaselineMean;
            public double BaselineM2;
            public double BaselineSd;

            public void ResetEma()
            {
                EmaNum = 0.0;
                EmaDen = 0.0;
                LastSampleUtc = null;
            }

            public void RecordSample(double value, DateTime sampleUtc, bool updateBaseline)
            {
                if (LastSampleUtc.HasValue)
                {
                    double dt = Math.Max(0.0, (sampleUtc - LastSampleUtc.Value).TotalSeconds);
                    double decay = Math.Exp(-dt / KinematicsTauSeconds);
                    EmaNum *= decay;
                    EmaDen *= decay;
                }

                EmaNum += value;
                EmaDen += 1.0;
                LastSampleUtc = sampleUtc;

                if (updateBaseline)
                {
                    BaselineCount++;
                    double delta = value - BaselineMean;
                    BaselineMean += delta / BaselineCount;
                    double delta2 = value - BaselineMean;
                    BaselineM2 += delta * delta2;
                }
            }

            public void FinalizeBaselineSd()
            {
                BaselineSd = BaselineCount >= 2
                    ? Math.Sqrt(Math.Max(0.0, BaselineM2 / (BaselineCount - 1)))
                    : 0.0;
            }

            public void ComputeZScore(bool isBaselineLocked, DateTime nowUtc, out float zScore, out float hasZ)
            {
                if (isBaselineLocked &&
                    BaselineCount >= MinBaselineSamples &&
                    BaselineSd > MinBaselineSdThreshold &&
                    LastSampleUtc.HasValue &&
                    EmaDen > 0.0 &&
                    (nowUtc - LastSampleUtc.Value).TotalSeconds <= MaxEmaStaleSeconds)
                {
                    double ema = EmaNum / EmaDen;
                    zScore = ClipZ((ema - BaselineMean) / BaselineSd);
                    hasZ = 1f;
                    return;
                }

                zScore = 0f;
                hasZ = 0f;
            }
        }

        [Serializable]
        private class PersistedBaseline
        {
            public bool isLocked;
            public double cumulativeActiveSeconds;
            public int tapCount;
            public double tapMean;
            public double tapM2;
            public double tapSd;
            public int radCount;
            public double radMean;
            public double radM2;
            public double radSd;
        }

        private readonly string _baselineFilePath;
        private readonly Dictionary<string, ActiveGesture> _activeGestures = new Dictionary<string, ActiveGesture>(8, StringComparer.Ordinal);
        private readonly HashSet<string> _seenTouchIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<string> _endedTouchIds = new List<string>(8);

        private double _touchEma10s;
        private DateTime? _lastActivityUtc;

        private KinematicsChannel _tapChannel;
        private KinematicsChannel _radChannel;

        private double _cumulativeActiveSeconds;
        private bool _isBaselineLocked;

        public bool HasActiveTouches => _activeGestures.Count > 0;
        public bool IsBaselineLocked => _isBaselineLocked;
        public double CumulativeActiveSeconds => _cumulativeActiveSeconds;

        public NX10TouchKinematicsTracker(string baselineFilePath = null)
        {
            _baselineFilePath = baselineFilePath;
            LoadBaseline();
        }

        public void AdvanceActiveTime(double deltaSeconds)
        {
            if (_isBaselineLocked || deltaSeconds <= 0.0 || double.IsNaN(deltaSeconds) || double.IsInfinity(deltaSeconds))
                return;

            _cumulativeActiveSeconds += deltaSeconds;
            TryLockBaseline();
        }

        public void ClearActiveGestures()
        {
            _activeGestures.Clear();
        }

        public void ResetSessionState()
        {
            _activeGestures.Clear();
            _touchEma10s = 0.0;
            _lastActivityUtc = null;
            _tapChannel.ResetEma();
            _radChannel.ResetEma();
        }

        public void SaveBaseline()
        {
            if (string.IsNullOrWhiteSpace(_baselineFilePath))
                return;

            try
            {
                string dir = Path.GetDirectoryName(_baselineFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var data = new PersistedBaseline
                {
                    isLocked = _isBaselineLocked,
                    cumulativeActiveSeconds = _cumulativeActiveSeconds,
                    tapCount = _tapChannel.BaselineCount,
                    tapMean = _tapChannel.BaselineMean,
                    tapM2 = _tapChannel.BaselineM2,
                    tapSd = _tapChannel.BaselineSd,
                    radCount = _radChannel.BaselineCount,
                    radMean = _radChannel.BaselineMean,
                    radM2 = _radChannel.BaselineM2,
                    radSd = _radChannel.BaselineSd
                };

                File.WriteAllText(_baselineFilePath, JsonConvert.SerializeObject(data));
            }
            catch
            {
                // Best-effort persistence; never disrupt gameplay on storage errors.
            }
        }

        public void ProcessTouchPoll(IList<NX10TouchSampleInput> touches, DateTime nowUtc)
        {
            _seenTouchIds.Clear();

            if (touches != null)
            {
                for (int i = 0; i < touches.Count; i++)
                {
                    NX10TouchSampleInput sample = touches[i];
                    string id = string.IsNullOrEmpty(sample.TouchId) ? "0" : sample.TouchId;
                    _seenTouchIds.Add(id);

                    bool isDown = string.Equals(sample.TouchType, "down", StringComparison.OrdinalIgnoreCase);
                    bool isEnd = string.Equals(sample.TouchType, "up", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(sample.TouchType, "cancelled", StringComparison.OrdinalIgnoreCase);

                    if (!_activeGestures.TryGetValue(id, out ActiveGesture gesture))
                    {
                        gesture = new ActiveGesture { StartUtc = nowUtc };
                    }
                    else if (isDown)
                    {
                        CompleteGesture(gesture, nowUtc);
                        gesture = new ActiveGesture { StartUtc = nowUtc };
                    }

                    if (!double.IsNaN(sample.TouchRadiusMm) && !double.IsInfinity(sample.TouchRadiusMm) && sample.TouchRadiusMm > 0.0)
                    {
                        gesture.RadiusSum += sample.TouchRadiusMm;
                        gesture.RadiusCount++;
                    }

                    if (isEnd)
                    {
                        CompleteGesture(gesture, nowUtc);
                        _activeGestures.Remove(id);
                    }
                    else
                    {
                        _activeGestures[id] = gesture;
                    }
                }
            }

            if (_activeGestures.Count > 0)
            {
                _endedTouchIds.Clear();
                foreach (var kvp in _activeGestures)
                {
                    if (!_seenTouchIds.Contains(kvp.Key))
                    {
                        _endedTouchIds.Add(kvp.Key);
                    }
                }

                for (int i = 0; i < _endedTouchIds.Count; i++)
                {
                    string disappearedId = _endedTouchIds[i];
                    ActiveGesture gesture = _activeGestures[disappearedId];
                    _activeGestures.Remove(disappearedId);
                    CompleteGesture(gesture, nowUtc);
                }
            }
        }

        public NX10TouchKinematicsSnapshot GetSnapshot(DateTime nowUtc)
        {
            float touchEma = 0f;
            if (_lastActivityUtc.HasValue)
            {
                double dt = Math.Max(0.0, (nowUtc - _lastActivityUtc.Value).TotalSeconds);
                touchEma = (float)(_touchEma10s * Math.Exp(-dt / ActivityTauSeconds));
            }

            _tapChannel.ComputeZScore(_isBaselineLocked, nowUtc, out float zDur, out float hasZDur);
            _radChannel.ComputeZScore(_isBaselineLocked, nowUtc, out float zRad, out float hasZRad);

            return new NX10TouchKinematicsSnapshot(touchEma, zDur, hasZDur, zRad, hasZRad);
        }

        private void CompleteGesture(ActiveGesture gesture, DateTime endUtc)
        {
            double rawDurMs = (endUtc - gesture.StartUtc).TotalMilliseconds;
            double durMs = Math.Max(MinGestureDurationMs, Math.Min(MaxGestureDurationMs, rawDurMs));

            if (_lastActivityUtc.HasValue)
            {
                double dt = Math.Max(0.0, (endUtc - _lastActivityUtc.Value).TotalSeconds);
                _touchEma10s *= Math.Exp(-dt / ActivityTauSeconds);
            }
            _touchEma10s += 1.0;
            _lastActivityUtc = endUtc;

            bool updateBaseline = !_isBaselineLocked;
            _tapChannel.RecordSample(durMs, endUtc, updateBaseline);

            if (gesture.RadiusCount > 0)
            {
                double meanRad = gesture.RadiusSum / gesture.RadiusCount;
                if (meanRad > 0.0)
                {
                    _radChannel.RecordSample(meanRad, endUtc, updateBaseline);
                }
            }

            if (updateBaseline)
            {
                TryLockBaseline();
            }
        }

        private void TryLockBaseline()
        {
            if (_isBaselineLocked ||
                _cumulativeActiveSeconds < BaselineDurationSeconds ||
                _tapChannel.BaselineCount < MinBaselineSamples)
            {
                return;
            }

            _isBaselineLocked = true;
            _tapChannel.FinalizeBaselineSd();
            _radChannel.FinalizeBaselineSd();
            SaveBaseline();
        }

        private void LoadBaseline()
        {
            if (string.IsNullOrWhiteSpace(_baselineFilePath) || !File.Exists(_baselineFilePath))
                return;

            try
            {
                string json = File.ReadAllText(_baselineFilePath);
                PersistedBaseline data = JsonConvert.DeserializeObject<PersistedBaseline>(json);
                if (data == null || data.cumulativeActiveSeconds < 0.0 ||
                    double.IsNaN(data.cumulativeActiveSeconds) || double.IsInfinity(data.cumulativeActiveSeconds))
                {
                    return;
                }

                _isBaselineLocked = data.isLocked;
                _cumulativeActiveSeconds = data.cumulativeActiveSeconds;
                _tapChannel.BaselineCount = Math.Max(0, data.tapCount);
                _tapChannel.BaselineMean = SanitizeFinite(data.tapMean);
                _tapChannel.BaselineM2 = Math.Max(0.0, SanitizeFinite(data.tapM2));
                _tapChannel.BaselineSd = Math.Max(0.0, SanitizeFinite(data.tapSd));
                _radChannel.BaselineCount = Math.Max(0, data.radCount);
                _radChannel.BaselineMean = SanitizeFinite(data.radMean);
                _radChannel.BaselineM2 = Math.Max(0.0, SanitizeFinite(data.radM2));
                _radChannel.BaselineSd = Math.Max(0.0, SanitizeFinite(data.radSd));
            }
            catch
            {
                // Ignore corrupt or unreadable persisted baseline; restart cleanly.
            }
        }

        private static double SanitizeFinite(double value)
        {
            return double.IsNaN(value) || double.IsInfinity(value) ? 0.0 : value;
        }

        private static float ClipZ(double z)
        {
            if (double.IsNaN(z) || double.IsInfinity(z))
                return 0f;

            if (z > ZScoreClip) return ZScoreClip;
            if (z < -ZScoreClip) return -ZScoreClip;
            return (float)z;
        }
    }
}
