using System;
using System.IO;
using Newtonsoft.Json;

namespace NX10Legacy
{
    /// <summary>One second of motion samples, as it stood when it ended.</summary>
    internal struct NX10LunaSecond
    {
        public long Number;
        public int AccelCount;
        public int GyroCount;
        public bool AccelValid;
        public bool GyroValid;
        public double LinearSum;

        // Features. The linear one is set with an accelerometer sample or more, the rotation ones with a gyroscope sample or more.
        public double LinearTremor;
        public double RotationEnergy;
        public bool HasRotationTremor;
        public double RotationTremor;

        // Scores against the baseline, for a valid second that ended after the lock.
        public bool HasZ;
        public float ZLinearTremor;
        public float ZPosture;
        public float ZRotationEnergy;
        public bool HasZRotationTremor;
        public float ZRotationTremor;
    }

    /// <summary>
    /// Sums motion samples by the second, learns a baseline from the first valid seconds, and reads how a recent
    /// window of seconds stands against that baseline. Times are seconds of a clock that never goes back.
    /// </summary>
    internal sealed class NX10LunaGateTracker
    {
        private const int FileVersion = 1;

        private const double MaxAccelSize = 100.0;
        private const double MaxGyroSize = 50.0;

        private const double GravityTauSeconds = 0.5;
        private const double GravityGapSeconds = 0.5;
        private const double MinStepSeconds = 0.002;
        private const double MaxStepSeconds = 0.5;

        private const int FirstBand = 8;
        private const int BandCount = 5;
        private const int SumsPerBand = 4;
        private const double TwoPi = 2.0 * Math.PI;

        private const int MinSamplesPerSecond = 25;
        private const int BaselineLengthSeconds = 180;
        private const int EligibleGyroSeconds = 120;
        private const double MinSpread = 0.1;
        private const double MaxZ = 5.0;

        private const int KeptSeconds = 20;
        private const int WarmUpSeconds = 15;
        private const int WindowFirstSecondsBack = 15;
        private const int WindowLastSecondsBack = 6;
        private const int MinValidSeconds = 7;
        private const int MinValidGyroSeconds = 6;
        private const double MaxRateSpread = 0.20;

        private const double FlaredZ = 0.75;
        private const double FlaredDistance = 1.40;
        private const double SettledDistance = 0.65;

        [Serializable]
        private class PersistedBaseline
        {
            public int version;
            public bool isLocked;
            public bool isEligible;
            public int validSeconds;
            public int validGyroSeconds;
            public int rotationTremorSeconds;
            public double linearTremorMean;
            public double linearTremorM2;
            public double rotationEnergyMean;
            public double rotationEnergyM2;
            public double rotationTremorMean;
            public double rotationTremorM2;
            public double gravitySumX;
            public double gravitySumY;
            public double gravitySumZ;
        }

        private readonly string _baselineFilePath;
        private readonly bool _hasGyroscope;

        // The open second. Each band holds four sums: value * cos, value * sin, cos, sin.
        private bool _isOpen;
        private long _openNumber;
        private int _accelCount;
        private double _linearSum;
        private double _gravitySumX;
        private double _gravitySumY;
        private double _gravitySumZ;
        private readonly double[] _accelBands = new double[BandCount * SumsPerBand];
        private int _gyroCount;
        private double _gyroSum;
        private double _gyroSquareSum;
        private double _gyroMax;
        private readonly double[] _gyroBands = new double[BandCount * SumsPerBand];

        // The gravity estimate.
        private bool _hasGravity;
        private double _gravityX;
        private double _gravityY;
        private double _gravityZ;
        private double _lastAccelTime;

        // The last seconds that ended.
        private readonly NX10LunaSecond[] _kept = new NX10LunaSecond[KeptSeconds];
        private int _keptNext;
        private int _keptCount;

        // The baseline.
        private int _validSeconds;
        private int _validGyroSeconds;
        private int _rotationTremorSeconds;
        private double _linearTremorMean;
        private double _linearTremorM2;
        private double _rotationEnergyMean;
        private double _rotationEnergyM2;
        private double _rotationTremorMean;
        private double _rotationTremorM2;
        private double _postureSumX;
        private double _postureSumY;
        private double _postureSumZ;
        private bool _isLocked;
        private bool _isEligible;
        private bool _hasLockSecond;
        private long _lockSecond;
        private bool _isDirty;

        /// <summary>Called with each second as it ends. For tests and tools.</summary>
        internal Action<NX10LunaSecond> SecondEnded;

        public NX10LunaGateTracker(string baselineFilePath = null, bool hasGyroscope = true)
        {
            _baselineFilePath = baselineFilePath;
            _hasGyroscope = hasGyroscope;

            if (_hasGyroscope)
            {
                LoadBaseline();
            }
        }

        public void AddAccel(double time, float x, float y, float z)
        {
            if (!_hasGyroscope || !IsFinite(time) || !IsFinite(x) || !IsFinite(y) || !IsFinite(z))
                return;

            if (Math.Sqrt((double)x * x + (double)y * y + (double)z * z) > MaxAccelSize)
                return;

            long second = (long)Math.Floor(time);
            Advance(second);

            double linear = 0.0;
            if (!_hasGravity || time - _lastAccelTime > GravityGapSeconds)
            {
                _gravityX = x;
                _gravityY = y;
                _gravityZ = z;
            }
            else
            {
                double dt = Math.Min(MaxStepSeconds, Math.Max(MinStepSeconds, time - _lastAccelTime));
                double alpha = dt / (GravityTauSeconds + dt);
                _gravityX += alpha * (x - _gravityX);
                _gravityY += alpha * (y - _gravityY);
                _gravityZ += alpha * (z - _gravityZ);

                double lx = x - _gravityX;
                double ly = y - _gravityY;
                double lz = z - _gravityZ;
                linear = Math.Sqrt(lx * lx + ly * ly + lz * lz);
            }

            _hasGravity = true;
            _lastAccelTime = time;

            _accelCount++;
            _linearSum += linear;
            _gravitySumX += _gravityX;
            _gravitySumY += _gravityY;
            _gravitySumZ += _gravityZ;
            AddToBands(_accelBands, linear, time - second);
        }

        public void AddGyro(double time, float x, float y, float z)
        {
            if (!_hasGyroscope || !IsFinite(time) || !IsFinite(x) || !IsFinite(y) || !IsFinite(z))
                return;

            double size = Math.Sqrt((double)x * x + (double)y * y + (double)z * z);
            if (size > MaxGyroSize)
                return;

            long second = (long)Math.Floor(time);
            Advance(second);

            _gyroCount++;
            _gyroSum += size;
            _gyroSquareSum += size * size;
            if (size > _gyroMax)
            {
                _gyroMax = size;
            }
            AddToBands(_gyroBands, size, time - second);
        }

        public NX10LunaReading Read(double time)
        {
            if (!_hasGyroscope)
                return NX10LunaReading.NotReady(NX10LunaGate.WhyNoGyroscope);

            long second = (long)Math.Floor(time);
            See(second);
            if (_isOpen && second > _openNumber)
            {
                EndOpenSecond(second);
            }

            if (!_isLocked)
                return NX10LunaReading.NotReady(NX10LunaGate.WhyCalibrating, _validSeconds);

            if (!_isEligible)
                return NX10LunaReading.NotReady(NX10LunaGate.WhyNoGyroscope, _validSeconds);

            if (_hasLockSecond && second - _lockSecond < WarmUpSeconds)
                return NX10LunaReading.NotReady(NX10LunaGate.WhyWarmUp, _validSeconds);

            long first = second - WindowFirstSecondsBack;
            long last = second - WindowLastSecondsBack;

            int valid = 0;
            int validGyro = 0;
            int withRotationTremor = 0;
            double countSum = 0.0;
            double countSquareSum = 0.0;
            double linearTremorSum = 0.0;
            double postureSum = 0.0;
            double rotationEnergySum = 0.0;
            double rotationTremorSum = 0.0;

            for (int i = 0; i < _keptCount; i++)
            {
                ref NX10LunaSecond kept = ref _kept[i];
                if (kept.Number < first || kept.Number > last || !kept.HasZ)
                    continue;

                valid++;
                countSum += kept.AccelCount;
                countSquareSum += (double)kept.AccelCount * kept.AccelCount;
                linearTremorSum += kept.ZLinearTremor;
                postureSum += kept.ZPosture;

                if (!kept.GyroValid)
                    continue;

                validGyro++;
                rotationEnergySum += kept.ZRotationEnergy;
                if (kept.HasZRotationTremor)
                {
                    withRotationTremor++;
                    rotationTremorSum += kept.ZRotationTremor;
                }
            }

            double rateSpread = 0.0;
            double linearTremor = 0.0;
            double posture = 0.0;
            if (valid > 0)
            {
                double countMean = countSum / valid;
                rateSpread = Math.Sqrt(Math.Max(0.0, countSquareSum / valid - countMean * countMean)) / countMean;
                linearTremor = linearTremorSum / valid;
                posture = postureSum / valid;
            }

            double rotationEnergy = validGyro > 0 ? rotationEnergySum / validGyro : 0.0;
            bool hasRotationTremor = withRotationTremor > 0;
            double rotationTremor = hasRotationTremor ? rotationTremorSum / withRotationTremor : 0.0;

            NX10LunaState state =
                valid < MinValidSeconds || validGyro < MinValidGyroSeconds || rateSpread > MaxRateSpread
                    ? NX10LunaState.Unsteady
                    : Classify(linearTremor, rotationEnergy, posture, hasRotationTremor, rotationTremor);

            return new NX10LunaReading(
                state,
                string.Empty,
                valid,
                validGyro,
                (float)rateSpread,
                (float)linearTremor,
                (float)rotationEnergy,
                (float)rotationTremor,
                (float)posture,
                (float)Distance(linearTremor, rotationEnergy, posture),
                _validSeconds);
        }

        /// <summary>The state of a steady window, from the means of its seconds' scores.</summary>
        internal static NX10LunaState Classify(
            double linearTremor,
            double rotationEnergy,
            double posture,
            bool hasRotationTremor,
            double rotationTremor)
        {
            double distance = Distance(linearTremor, rotationEnergy, posture);

            if (rotationEnergy >= FlaredZ || (hasRotationTremor && rotationTremor >= FlaredZ) || distance >= FlaredDistance)
                return NX10LunaState.Flared;

            if (distance <= SettledDistance && rotationEnergy <= 0.0)
                return NX10LunaState.Settled;

            return NX10LunaState.Neutral;
        }

        internal static double Distance(double linearTremor, double rotationEnergy, double posture)
        {
            return Math.Sqrt((linearTremor * linearTremor + rotationEnergy * rotationEnergy + posture * posture) / 3.0);
        }

        public void ResetSessionState()
        {
            _keptNext = 0;
            _keptCount = 0;
            ClearOpenSecond();
            _hasGravity = false;
        }

        public void OnPause()
        {
            ClearOpenSecond();
            _hasGravity = false;
            SaveBaseline();
        }

        public void SaveBaseline()
        {
            if (!_isDirty || string.IsNullOrWhiteSpace(_baselineFilePath))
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
                    version = FileVersion,
                    isLocked = _isLocked,
                    isEligible = _isEligible,
                    validSeconds = _validSeconds,
                    validGyroSeconds = _validGyroSeconds,
                    rotationTremorSeconds = _rotationTremorSeconds,
                    linearTremorMean = _linearTremorMean,
                    linearTremorM2 = _linearTremorM2,
                    rotationEnergyMean = _rotationEnergyMean,
                    rotationEnergyM2 = _rotationEnergyM2,
                    rotationTremorMean = _rotationTremorMean,
                    rotationTremorM2 = _rotationTremorM2,
                    gravitySumX = _postureSumX,
                    gravitySumY = _postureSumY,
                    gravitySumZ = _postureSumZ
                };

                File.WriteAllText(_baselineFilePath, JsonConvert.SerializeObject(data));
                _isDirty = false;
            }
            catch
            {
                // Best-effort persistence; never disrupt gameplay on storage errors.
            }
        }

        public void ResetBaseline()
        {
            ClearBaseline();
            ResetSessionState();
            _isDirty = false;

            if (string.IsNullOrWhiteSpace(_baselineFilePath))
                return;

            try
            {
                if (File.Exists(_baselineFilePath))
                {
                    File.Delete(_baselineFilePath);
                }
            }
            catch
            {
                // The file could not be taken away: the next save writes the empty baseline over it.
                _isDirty = true;
            }
        }

        private void See(long second)
        {
            // A baseline that was loaded locked counts as locked at the first second seen in this run.
            if (_isLocked && !_hasLockSecond)
            {
                _hasLockSecond = true;
                _lockSecond = second;
            }
        }

        private void Advance(long second)
        {
            See(second);

            if (_isOpen && second > _openNumber)
            {
                EndOpenSecond(second);
            }

            if (!_isOpen)
            {
                _isOpen = true;
                _openNumber = second;
            }
        }

        private static void AddToBands(double[] bands, double value, double phase)
        {
            for (int k = 0; k < BandCount; k++)
            {
                double angle = TwoPi * (FirstBand + k) * phase;
                double cos = Math.Cos(angle);
                double sin = Math.Sin(angle);
                int at = k * SumsPerBand;
                bands[at] += value * cos;
                bands[at + 1] += value * sin;
                bands[at + 2] += cos;
                bands[at + 3] += sin;
            }
        }

        private static double BandPower(double[] bands, int count, double valueSum)
        {
            double mean = valueSum / count;
            double power = 0.0;
            for (int k = 0; k < BandCount; k++)
            {
                int at = k * SumsPerBand;
                double re = bands[at] - mean * bands[at + 2];
                double im = bands[at + 1] - mean * bands[at + 3];
                power += re * re + im * im;
            }

            return power / ((double)count * count);
        }

        private void EndOpenSecond(long nowSecond)
        {
            NX10LunaSecond ended = default;
            ended.Number = _openNumber;
            ended.AccelCount = _accelCount;
            ended.GyroCount = _gyroCount;
            ended.LinearSum = _linearSum;

            double gravitySize = Math.Sqrt(
                _gravitySumX * _gravitySumX + _gravitySumY * _gravitySumY + _gravitySumZ * _gravitySumZ);
            ended.AccelValid = _accelCount >= MinSamplesPerSecond && _linearSum > 0.0 && gravitySize > 0.0;
            ended.GyroValid = ended.AccelValid && _gyroCount >= MinSamplesPerSecond && _gyroMax > 0.0;

            if (_accelCount > 0)
            {
                ended.LinearTremor = Math.Log(1e-6 + BandPower(_accelBands, _accelCount, _linearSum));
            }

            if (_gyroCount > 0)
            {
                ended.RotationEnergy = Math.Log(Math.Max(_gyroSquareSum / _gyroCount, 1e-9));
                double power = BandPower(_gyroBands, _gyroCount, _gyroSum);
                if (power > 1e-12)
                {
                    ended.HasRotationTremor = true;
                    ended.RotationTremor = Math.Log(power);
                }
            }

            if (ended.AccelValid)
            {
                double unitX = _gravitySumX / gravitySize;
                double unitY = _gravitySumY / gravitySize;
                double unitZ = _gravitySumZ / gravitySize;

                if (_isLocked)
                {
                    Score(ref ended, unitX, unitY, unitZ);
                }
                else
                {
                    Learn(ref ended, unitX, unitY, unitZ, nowSecond);
                }
            }

            _kept[_keptNext] = ended;
            _keptNext = (_keptNext + 1) % KeptSeconds;
            if (_keptCount < KeptSeconds)
            {
                _keptCount++;
            }

            ClearOpenSecond();
            SecondEnded?.Invoke(ended);
        }

        private void Learn(ref NX10LunaSecond ended, double unitX, double unitY, double unitZ, long nowSecond)
        {
            _validSeconds++;
            AddToRunning(ref _linearTremorMean, ref _linearTremorM2, _validSeconds, ended.LinearTremor);
            _postureSumX += unitX;
            _postureSumY += unitY;
            _postureSumZ += unitZ;

            if (ended.GyroValid)
            {
                _validGyroSeconds++;
                AddToRunning(ref _rotationEnergyMean, ref _rotationEnergyM2, _validGyroSeconds, ended.RotationEnergy);

                if (ended.HasRotationTremor)
                {
                    _rotationTremorSeconds++;
                    AddToRunning(ref _rotationTremorMean, ref _rotationTremorM2, _rotationTremorSeconds, ended.RotationTremor);
                }
            }

            _isDirty = true;

            if (_validSeconds >= BaselineLengthSeconds)
            {
                _isLocked = true;
                _isEligible = _validGyroSeconds >= EligibleGyroSeconds;
                _hasLockSecond = true;
                _lockSecond = nowSecond;
                SaveBaseline();
            }
        }

        private void Score(ref NX10LunaSecond ended, double unitX, double unitY, double unitZ)
        {
            ended.HasZ = true;
            ended.ZLinearTremor = ToZ(ended.LinearTremor, _linearTremorMean, _linearTremorM2, _validSeconds);

            double dx = unitX - _postureSumX / _validSeconds;
            double dy = unitY - _postureSumY / _validSeconds;
            double dz = unitZ - _postureSumZ / _validSeconds;
            ended.ZPosture = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);

            if (!ended.GyroValid)
                return;

            ended.ZRotationEnergy = ToZ(ended.RotationEnergy, _rotationEnergyMean, _rotationEnergyM2, _validGyroSeconds);

            if (ended.HasRotationTremor && _rotationTremorSeconds >= 2)
            {
                ended.HasZRotationTremor = true;
                ended.ZRotationTremor = ToZ(ended.RotationTremor, _rotationTremorMean, _rotationTremorM2, _rotationTremorSeconds);
            }
        }

        private static void AddToRunning(ref double mean, ref double m2, int count, double value)
        {
            double delta = value - mean;
            mean += delta / count;
            m2 += delta * (value - mean);
        }

        private static float ToZ(double value, double mean, double m2, int count)
        {
            double spread = count > 0 ? Math.Max(MinSpread, Math.Sqrt(Math.Max(0.0, m2 / count))) : MinSpread;
            double z = (value - mean) / spread;
            if (double.IsNaN(z))
                return 0f;

            return (float)Math.Max(-MaxZ, Math.Min(MaxZ, z));
        }

        private void ClearOpenSecond()
        {
            _isOpen = false;
            _accelCount = 0;
            _linearSum = 0.0;
            _gravitySumX = 0.0;
            _gravitySumY = 0.0;
            _gravitySumZ = 0.0;
            Array.Clear(_accelBands, 0, _accelBands.Length);
            _gyroCount = 0;
            _gyroSum = 0.0;
            _gyroSquareSum = 0.0;
            _gyroMax = 0.0;
            Array.Clear(_gyroBands, 0, _gyroBands.Length);
        }

        private void ClearBaseline()
        {
            _validSeconds = 0;
            _validGyroSeconds = 0;
            _rotationTremorSeconds = 0;
            _linearTremorMean = 0.0;
            _linearTremorM2 = 0.0;
            _rotationEnergyMean = 0.0;
            _rotationEnergyM2 = 0.0;
            _rotationTremorMean = 0.0;
            _rotationTremorM2 = 0.0;
            _postureSumX = 0.0;
            _postureSumY = 0.0;
            _postureSumZ = 0.0;
            _isLocked = false;
            _isEligible = false;
            _hasLockSecond = false;
            _lockSecond = 0;
        }

        private void LoadBaseline()
        {
            if (string.IsNullOrWhiteSpace(_baselineFilePath) || !File.Exists(_baselineFilePath))
                return;

            try
            {
                string json = File.ReadAllText(_baselineFilePath);
                PersistedBaseline data = JsonConvert.DeserializeObject<PersistedBaseline>(json);
                if (data == null || data.version != FileVersion ||
                    data.validSeconds < 0 || data.validGyroSeconds < 0 || data.rotationTremorSeconds < 0 ||
                    (data.isLocked && data.validSeconds < BaselineLengthSeconds) ||
                    !IsFinite(data.linearTremorMean) || !IsFinite(data.linearTremorM2) ||
                    !IsFinite(data.rotationEnergyMean) || !IsFinite(data.rotationEnergyM2) ||
                    !IsFinite(data.rotationTremorMean) || !IsFinite(data.rotationTremorM2) ||
                    !IsFinite(data.gravitySumX) || !IsFinite(data.gravitySumY) || !IsFinite(data.gravitySumZ))
                {
                    return;
                }

                _isLocked = data.isLocked;
                _isEligible = data.isEligible;
                _validSeconds = data.validSeconds;
                _validGyroSeconds = data.validGyroSeconds;
                _rotationTremorSeconds = data.rotationTremorSeconds;
                _linearTremorMean = data.linearTremorMean;
                _linearTremorM2 = data.linearTremorM2;
                _rotationEnergyMean = data.rotationEnergyMean;
                _rotationEnergyM2 = data.rotationEnergyM2;
                _rotationTremorMean = data.rotationTremorMean;
                _rotationTremorM2 = data.rotationTremorM2;
                _postureSumX = data.gravitySumX;
                _postureSumY = data.gravitySumY;
                _postureSumZ = data.gravitySumZ;
            }
            catch
            {
                // Ignore corrupt or unreadable persisted baseline; restart cleanly.
            }
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }
}
