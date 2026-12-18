using System;
using System.Collections.Generic;

namespace NX10Legacy
{
    public enum NX10LunaGateMode { Off = 0, LogOnly = 1, On = 2 }

    public enum NX10LunaState { NotReady = 0, Unsteady = 1, Settled = 2, Neutral = 3, Flared = 4 }

    public enum NX10AdAnswerReason { Model = 0, NoSession = 1, ModelNotReady = 2, GateUnsteady = 3, GateSettled = 4 }

    public readonly struct NX10LunaReading
    {
        private readonly string _notReadyWhy;

        public NX10LunaState State { get; }

        /// <summary>"" unless the state is NotReady; then "off", "calibrating", "no_gyroscope", "warm_up" or "error".</summary>
        public string NotReadyWhy => _notReadyWhy ?? string.Empty;

        /// <summary>Valid seconds of the window's ten.</summary>
        public int ValidSeconds { get; }
        public int ValidGyroSeconds { get; }
        public float RateSpread { get; }
        public float LinearTremor { get; }
        public float RotationEnergy { get; }

        /// <summary>0 when the window has none.</summary>
        public float RotationTremor { get; }
        public float Posture { get; }
        public float Distance { get; }

        /// <summary>Valid seconds learned, 180 once locked.</summary>
        public int BaselineSeconds { get; }

        internal NX10LunaReading(
            NX10LunaState state,
            string notReadyWhy,
            int validSeconds,
            int validGyroSeconds,
            float rateSpread,
            float linearTremor,
            float rotationEnergy,
            float rotationTremor,
            float posture,
            float distance,
            int baselineSeconds)
        {
            State = state;
            _notReadyWhy = notReadyWhy;
            ValidSeconds = validSeconds;
            ValidGyroSeconds = validGyroSeconds;
            RateSpread = rateSpread;
            LinearTremor = linearTremor;
            RotationEnergy = rotationEnergy;
            RotationTremor = rotationTremor;
            Posture = posture;
            Distance = distance;
            BaselineSeconds = baselineSeconds;
        }

        internal static NX10LunaReading NotReady(string why, int baselineSeconds = 0)
        {
            return new NX10LunaReading(NX10LunaState.NotReady, why, 0, 0, 0f, 0f, 0f, 0f, 0f, 0f, baselineSeconds);
        }
    }

    public readonly struct NX10AdAnswer
    {
        /// <summary>True: do as ShouldShow says. False: the caller uses its own rule.</summary>
        public bool HasResult { get; }

        /// <summary>False whenever HasResult is false.</summary>
        public bool ShouldShow { get; }

        /// <summary>The model's first number, 0 when it did not run.</summary>
        public float Score { get; }

        /// <summary>0 when the model did not run.</summary>
        public float Threshold { get; }

        /// <summary>The model's numbers, null when it did not run.</summary>
        public float[] Scores { get; }
        public NX10AdAnswerReason Reason { get; }
        public NX10LunaGateMode Mode { get; }
        public NX10LunaReading Gate { get; }

        internal NX10AdAnswer(
            bool hasResult,
            bool shouldShow,
            float score,
            float threshold,
            float[] scores,
            NX10AdAnswerReason reason,
            NX10LunaGateMode mode,
            NX10LunaReading gate)
        {
            HasResult = hasResult;
            ShouldShow = shouldShow;
            Score = score;
            Threshold = threshold;
            Scores = scores;
            Reason = reason;
            Mode = mode;
            Gate = gate;
        }

        internal static NX10AdAnswer NoResult(NX10AdAnswerReason reason, NX10LunaGateMode mode, NX10LunaReading gate)
        {
            return new NX10AdAnswer(false, false, 0f, 0f, null, reason, mode, gate);
        }

        public Dictionary<string, object> ToEventFields()
        {
            return new Dictionary<string, object>(13)
            {
                { "luna_mode", NX10LunaGate.Word(Mode) },
                { "luna_state", NX10LunaGate.Word(Gate.State) },
                { "luna_not_ready_why", Gate.NotReadyWhy },
                { "luna_reason", NX10LunaGate.Word(Reason) },
                { "luna_valid_seconds", Gate.ValidSeconds },
                { "luna_valid_gyro_seconds", Gate.ValidGyroSeconds },
                { "luna_rate_spread", NX10LunaGate.ToThreePlaces(Gate.RateSpread) },
                { "luna_z_lt", NX10LunaGate.ToThreePlaces(Gate.LinearTremor) },
                { "luna_z_re", NX10LunaGate.ToThreePlaces(Gate.RotationEnergy) },
                { "luna_z_rt", NX10LunaGate.ToThreePlaces(Gate.RotationTremor) },
                { "luna_z_post", NX10LunaGate.ToThreePlaces(Gate.Posture) },
                { "luna_distance", NX10LunaGate.ToThreePlaces(Gate.Distance) },
                { "luna_baseline_seconds", Gate.BaselineSeconds },
            };
        }
    }

    internal static class NX10LunaGate
    {
        internal const string WhyOff = "off";
        internal const string WhyCalibrating = "calibrating";
        internal const string WhyNoGyroscope = "no_gyroscope";
        internal const string WhyWarmUp = "warm_up";
        internal const string WhyError = "error";

        /// <summary>
        /// Whether the model runs for a mode and a gate state. When it does not, the reason says which state answered.
        /// </summary>
        internal static bool ModelRuns(NX10LunaGateMode mode, NX10LunaState state, out NX10AdAnswerReason reason)
        {
            if (mode == NX10LunaGateMode.On && state == NX10LunaState.Unsteady)
            {
                reason = NX10AdAnswerReason.GateUnsteady;
                return false;
            }

            if (mode == NX10LunaGateMode.On && state == NX10LunaState.Settled)
            {
                reason = NX10AdAnswerReason.GateSettled;
                return false;
            }

            reason = NX10AdAnswerReason.Model;
            return true;
        }

        internal static string Word(NX10LunaGateMode mode)
        {
            switch (mode)
            {
                case NX10LunaGateMode.LogOnly: return "log_only";
                case NX10LunaGateMode.On: return "on";
                default: return "off";
            }
        }

        internal static string Word(NX10LunaState state)
        {
            switch (state)
            {
                case NX10LunaState.Unsteady: return "unsteady";
                case NX10LunaState.Settled: return "settled";
                case NX10LunaState.Neutral: return "neutral";
                case NX10LunaState.Flared: return "flared";
                default: return "not_ready";
            }
        }

        internal static string Word(NX10AdAnswerReason reason)
        {
            switch (reason)
            {
                case NX10AdAnswerReason.NoSession: return "no_session";
                case NX10AdAnswerReason.ModelNotReady: return "model_not_ready";
                case NX10AdAnswerReason.GateUnsteady: return "gate_unsteady";
                case NX10AdAnswerReason.GateSettled: return "gate_settled";
                default: return "model";
            }
        }

        internal static double ToThreePlaces(float value)
        {
            double rounded = Math.Round((double)value, 3, MidpointRounding.AwayFromZero);
            return rounded == 0.0 ? 0.0 : rounded;
        }
    }
}
