using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace NX10Legacy.Tests
{
    /// <summary>Feeds a tracker whole seconds of samples whose features are known.</summary>
    internal static class LunaGateFeed
    {
        internal const double TwoPi = 2.0 * Math.PI;

        /// <summary>
        /// One second of both sensors, in the order of time. The accelerometer holds gravity on z with a 5 Hz sway
        /// of 0.5 on x. The gyroscope gives scale * (2 + 0.2 cos(2 pi 10 u)) on x: a band power of 0.01 scale^2 and a
        /// mean square of 4.02 scale^2.
        /// </summary>
        internal static void Second(
            NX10LunaGateTracker tracker,
            long second,
            int accelCount = 30,
            int gyroCount = 30,
            double gyroScale = 1.0,
            Func<int, double> gyroShift = null)
        {
            int a = 0;
            int g = 0;
            while (a < accelCount || g < gyroCount)
            {
                double accelPhase = a < accelCount ? (double)a / accelCount : double.MaxValue;
                double gyroPhase = g < gyroCount
                    ? (double)g / gyroCount + (gyroShift != null ? gyroShift(g) : 0.0)
                    : double.MaxValue;

                if (accelPhase <= gyroPhase)
                {
                    tracker.AddAccel(second + accelPhase, (float)(0.5 * Math.Sin(TwoPi * 5.0 * accelPhase)), 0f, 9.81f);
                    a++;
                }
                else
                {
                    double rate = gyroScale * (2.0 + 0.2 * Math.Cos(TwoPi * 10.0 * gyroPhase));
                    tracker.AddGyro(second + gyroPhase, (float)rate, 0f, 0f);
                    g++;
                }
            }
        }

        internal static void Seconds(
            NX10LunaGateTracker tracker,
            long first,
            int count,
            int accelCount = 30,
            int gyroCount = 30,
            double gyroScale = 1.0)
        {
            for (long second = first; second < first + count; second++)
            {
                Second(tracker, second, accelCount, gyroCount, gyroScale);
            }
        }

        /// <summary>A tracker that learned 180 equal seconds from <paramref name="first"/> on, and locked at first + 180.</summary>
        internal static NX10LunaGateTracker Locked(string path, long first = 0)
        {
            var tracker = new NX10LunaGateTracker(path);
            Seconds(tracker, first, 180);
            tracker.Read(first + 180);
            return tracker;
        }

        internal static List<NX10LunaSecond> Capture(NX10LunaGateTracker tracker)
        {
            var ended = new List<NX10LunaSecond>();
            tracker.SecondEnded = ended.Add;
            return ended;
        }
    }

    public class LunaGateTrackerTests
    {
        private string _tempDir;
        private string _baselinePath;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "nx10_luna_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _baselinePath = Path.Combine(_tempDir, "LunaGate", "baseline_v1.json");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }

        private static void AssertNotReady(NX10LunaReading reading, string why, int baselineSeconds)
        {
            Assert.AreEqual(NX10LunaState.NotReady, reading.State);
            Assert.AreEqual(why, reading.NotReadyWhy);
            Assert.AreEqual(baselineSeconds, reading.BaselineSeconds);
        }

        [TestCase(30)]
        [TestCase(40)]
        public void GyroscopeTone_GivesItsBandPowerAndItsMeanSquare(int gyroCount)
        {
            var tracker = new NX10LunaGateTracker();
            List<NX10LunaSecond> ended = LunaGateFeed.Capture(tracker);

            LunaGateFeed.Second(tracker, 3, 30, gyroCount);
            tracker.Read(4.0);

            // 2 + 0.2 cos(2 pi 10 u): the band power is (0.2 / 2)^2 = 0.01 and the mean square is 4 + 0.2^2 / 2 = 4.02.
            Assert.AreEqual(1, ended.Count);
            Assert.AreEqual(3, ended[0].Number);
            Assert.AreEqual(gyroCount, ended[0].GyroCount);
            Assert.IsTrue(ended[0].GyroValid);
            Assert.IsTrue(ended[0].HasRotationTremor);
            Assert.AreEqual(-4.60517, ended[0].RotationTremor, 1e-4, "ln 0.01");
            Assert.AreEqual(1.39128, ended[0].RotationEnergy, 1e-4, "ln 4.02");
        }

        [Test]
        public void GyroscopeTone_WithTimesThatJitter_StaysNearItsBandPower()
        {
            var tracker = new NX10LunaGateTracker();
            List<NX10LunaSecond> ended = LunaGateFeed.Capture(tracker);

            // Each time is moved by up to 2 milliseconds, and the value is taken at the moved time.
            // The first sample only moves forward, to stay in its second.
            LunaGateFeed.Second(tracker, 3, 30, 30, 1.0, i =>
            {
                double shift = 0.002 * Math.Sin(12.9898 * (i + 1));
                return i == 0 ? Math.Abs(shift) : shift;
            });
            tracker.Read(4.0);

            Assert.AreEqual(1, ended.Count);
            Assert.AreEqual(30, ended[0].GyroCount);
            Assert.IsTrue(ended[0].HasRotationTremor);
            Assert.AreEqual(-4.60517, ended[0].RotationTremor, 0.15);
        }

        [Test]
        public void GravityFilter_Step_LeavesTheRestAsTheLinearPart()
        {
            var tracker = new NX10LunaGateTracker();
            List<NX10LunaSecond> ended = LunaGateFeed.Capture(tracker);

            tracker.AddAccel(7.25, 0f, 0f, 9.81f);
            tracker.AddAccel(7.25 + 1.0 / 30.0, 0f, 0f, 10.81f);
            tracker.Read(8.0);

            // alpha = (1 / 30) / (0.5 + 1 / 30) = 0.0625: gravity moves to 9.8725, and 10.81 - 9.8725 = 0.9375 is left.
            Assert.AreEqual(1, ended.Count);
            Assert.AreEqual(2, ended[0].AccelCount);
            Assert.AreEqual(0.9375, ended[0].LinearSum, 1e-4);
        }

        [Test]
        public void GravityFilter_StartsAgain_AfterAGapOfMoreThanHalfASecond_AndAfterAPause()
        {
            var tracker = new NX10LunaGateTracker();
            List<NX10LunaSecond> ended = LunaGateFeed.Capture(tracker);

            // Half a second exactly is no gap: alpha = 0.5 / (0.5 + 0.5), and half of the step of 1 is left.
            tracker.AddAccel(10.0, 0f, 0f, 9.81f);
            tracker.AddAccel(10.5, 0f, 0f, 10.81f);

            // More than half a second: gravity is the sample, and nothing is left.
            tracker.AddAccel(12.0, 0f, 0f, 9.81f);
            tracker.AddAccel(12.75, 0f, 0f, 10.81f);

            // A pause drops the open second and the estimate: the next sample starts both again.
            tracker.AddAccel(14.0, 0f, 0f, 9.81f);
            tracker.OnPause();
            tracker.AddAccel(14.0 + 1.0 / 30.0, 0f, 0f, 10.81f);
            tracker.Read(15.0);

            Assert.AreEqual(3, ended.Count);
            Assert.AreEqual(0.5, ended[0].LinearSum, 1e-4);
            Assert.AreEqual(2, ended[1].AccelCount);
            Assert.AreEqual(0.0, ended[1].LinearSum, 1e-9);
            Assert.AreEqual(1, ended[2].AccelCount);
            Assert.AreEqual(0.0, ended[2].LinearSum, 1e-9);
        }

        [Test]
        public void Second_IsValid_WithMotionAnd25SamplesOfEachSensor()
        {
            var tracker = new NX10LunaGateTracker();
            List<NX10LunaSecond> ended = LunaGateFeed.Capture(tracker);

            // Second 0: 30 samples that are all the same vector have no linear part.
            for (int i = 0; i < 30; i++)
            {
                tracker.AddAccel(i / 30.0, 0f, 0f, 9.81f);
            }

            LunaGateFeed.Second(tracker, 1, 24, 30);
            LunaGateFeed.Second(tracker, 2, 25, 24);
            LunaGateFeed.Second(tracker, 3, 25, 25);
            tracker.Read(4.0);

            Assert.AreEqual(4, ended.Count);

            Assert.AreEqual(30, ended[0].AccelCount);
            Assert.AreEqual(0.0, ended[0].LinearSum);
            Assert.IsFalse(ended[0].AccelValid);

            Assert.AreEqual(24, ended[1].AccelCount);
            Assert.IsFalse(ended[1].AccelValid);
            Assert.IsFalse(ended[1].GyroValid, "a second that is not accelerometer-valid is not gyroscope-valid");

            Assert.AreEqual(25, ended[2].AccelCount);
            Assert.IsTrue(ended[2].AccelValid);
            Assert.AreEqual(24, ended[2].GyroCount);
            Assert.IsFalse(ended[2].GyroValid);

            Assert.IsTrue(ended[3].AccelValid);
            Assert.AreEqual(25, ended[3].GyroCount);
            Assert.IsTrue(ended[3].GyroValid);

            // Only the two valid seconds were learned.
            Assert.AreEqual(2, tracker.Read(4.0).BaselineSeconds);
        }

        [Test]
        public void DroppedSample_IsInNoCount()
        {
            var tracker = new NX10LunaGateTracker();
            List<NX10LunaSecond> ended = LunaGateFeed.Capture(tracker);

            // Dropped: a component that is no number or is infinite, an accelerometer size over 100, a gyroscope size over 50.
            tracker.AddAccel(5.0, float.NaN, 0f, 9.81f);
            tracker.AddAccel(5.0, 0f, float.PositiveInfinity, 9.81f);
            tracker.AddAccel(5.0, 0f, 0f, 100.01f);
            tracker.AddGyro(5.0, 0f, float.NaN, 0f);
            tracker.AddGyro(5.0, float.NegativeInfinity, 0f, 0f);
            tracker.AddGyro(5.0, 0f, 50.01f, 0f);
            tracker.Read(6.0);
            Assert.AreEqual(0, ended.Count, "dropped samples open no second");

            tracker.AddAccel(7.0, 0f, 0f, 100.01f);
            tracker.AddGyro(7.0, 0f, 50.01f, 0f);
            LunaGateFeed.Second(tracker, 7, 25, 25);
            tracker.Read(8.0);
            Assert.AreEqual(1, ended.Count);
            Assert.AreEqual(25, ended[0].AccelCount);
            Assert.AreEqual(25, ended[0].GyroCount);
            Assert.IsTrue(ended[0].GyroValid);

            // Kept: sizes of 100 and 50 exactly.
            tracker.AddAccel(9.0, 0f, 0f, 100f);
            tracker.AddGyro(9.5, 50f, 0f, 0f);
            tracker.Read(10.0);
            Assert.AreEqual(2, ended.Count);
            Assert.AreEqual(1, ended[1].AccelCount);
            Assert.AreEqual(1, ended[1].GyroCount);
        }

        [Test]
        public void Lock_After180ValidSeconds_With120GyroscopeSeconds_IsEligible_AndWarmsUpFor15Seconds()
        {
            var tracker = new NX10LunaGateTracker(_baselinePath);
            LunaGateFeed.Seconds(tracker, 0, 120);
            LunaGateFeed.Seconds(tracker, 120, 60, 30, 0);

            // Second 179 is still open: 179 seconds are learned.
            AssertNotReady(tracker.Read(179.5), "calibrating", 179);
            Assert.IsFalse(File.Exists(_baselinePath));

            // The ask in second 180 ends second 179, and the baseline locks there.
            AssertNotReady(tracker.Read(180.0), "warm_up", 180);
            Assert.IsTrue(File.Exists(_baselinePath), "the file is written at the lock");
            AssertNotReady(tracker.Read(194.99), "warm_up", 180);

            NX10LunaReading after = tracker.Read(195.0);
            Assert.AreNotEqual(NX10LunaState.NotReady, after.State);
            Assert.AreEqual(string.Empty, after.NotReadyWhy);
            Assert.AreEqual(180, after.BaselineSeconds);
        }

        [Test]
        public void Lock_With119GyroscopeSeconds_IsNotEligible_ForGood()
        {
            var tracker = new NX10LunaGateTracker(_baselinePath);
            LunaGateFeed.Seconds(tracker, 0, 119);
            LunaGateFeed.Seconds(tracker, 119, 61, 30, 0);

            AssertNotReady(tracker.Read(179.5), "calibrating", 179);
            AssertNotReady(tracker.Read(180.0), "no_gyroscope", 180);

            LunaGateFeed.Seconds(tracker, 180, 30);
            AssertNotReady(tracker.Read(210.0), "no_gyroscope", 180);
            AssertNotReady(new NX10LunaGateTracker(_baselinePath).Read(0.0), "no_gyroscope", 180);
        }

        [Test]
        public void Tracker_MadeWithNoGyroscope_ReadsNoGyroscope_AndDoesNoWork()
        {
            var tracker = new NX10LunaGateTracker(_baselinePath, false);
            List<NX10LunaSecond> ended = LunaGateFeed.Capture(tracker);
            AssertNotReady(tracker.Read(0.0), "no_gyroscope", 0);

            LunaGateFeed.Seconds(tracker, 0, 181);
            tracker.SaveBaseline();

            AssertNotReady(tracker.Read(200.0), "no_gyroscope", 0);
            Assert.AreEqual(0, ended.Count);
            Assert.IsFalse(File.Exists(_baselinePath));
        }

        [Test]
        public void Window_WithUnevenSampleRates_IsUnsteadyAboveASpreadOfAFifth()
        {
            // Accelerometer counts of 28 five times and 40 five times: mean 34, spread 6, 6 / 34 = 0.1765.
            NX10LunaGateTracker even = LunaGateFeed.Locked(null);
            LunaGateFeed.Seconds(even, 180, 5, 28);
            LunaGateFeed.Seconds(even, 185, 5, 40);
            NX10LunaReading steady = even.Read(195.0);
            Assert.AreEqual(10, steady.ValidSeconds);
            Assert.AreEqual(10, steady.ValidGyroSeconds);
            Assert.AreEqual(0.1765f, steady.RateSpread, 1e-4f);
            Assert.AreNotEqual(NX10LunaState.Unsteady, steady.State);
            Assert.AreNotEqual(NX10LunaState.NotReady, steady.State);

            // Counts of 25 five times and 40 five times: mean 32.5, spread 7.5, 7.5 / 32.5 = 0.2308.
            NX10LunaGateTracker uneven = LunaGateFeed.Locked(null);
            LunaGateFeed.Seconds(uneven, 180, 5, 25);
            LunaGateFeed.Seconds(uneven, 185, 5, 40);
            NX10LunaReading unsteady = uneven.Read(195.0);
            Assert.AreEqual(10, unsteady.ValidSeconds);
            Assert.AreEqual(10, unsteady.ValidGyroSeconds);
            Assert.AreEqual(0.2308f, unsteady.RateSpread, 1e-4f);
            Assert.AreEqual(NX10LunaState.Unsteady, unsteady.State);
        }

        [Test]
        public void Window_WithTooFewValidSeconds_IsUnsteady()
        {
            // Six valid seconds of the ten.
            NX10LunaGateTracker six = LunaGateFeed.Locked(null);
            LunaGateFeed.Seconds(six, 180, 6);
            LunaGateFeed.Seconds(six, 186, 4, 24);
            NX10LunaReading sixValid = six.Read(195.0);
            Assert.AreEqual(6, sixValid.ValidSeconds);
            Assert.AreEqual(6, sixValid.ValidGyroSeconds);
            Assert.AreEqual(NX10LunaState.Unsteady, sixValid.State);

            // Seven valid seconds, five of them gyroscope-valid.
            NX10LunaGateTracker fiveGyro = LunaGateFeed.Locked(null);
            LunaGateFeed.Seconds(fiveGyro, 180, 5);
            LunaGateFeed.Seconds(fiveGyro, 185, 2, 30, 24);
            LunaGateFeed.Seconds(fiveGyro, 187, 3, 24);
            NX10LunaReading sevenWithFive = fiveGyro.Read(195.0);
            Assert.AreEqual(7, sevenWithFive.ValidSeconds);
            Assert.AreEqual(5, sevenWithFive.ValidGyroSeconds);
            Assert.AreEqual(NX10LunaState.Unsteady, sevenWithFive.State);

            // Seven valid seconds, six of them gyroscope-valid, are enough.
            NX10LunaGateTracker sixGyro = LunaGateFeed.Locked(null);
            LunaGateFeed.Seconds(sixGyro, 180, 6);
            LunaGateFeed.Seconds(sixGyro, 186, 1, 30, 24);
            LunaGateFeed.Seconds(sixGyro, 187, 3, 24);
            NX10LunaReading sevenWithSix = sixGyro.Read(195.0);
            Assert.AreEqual(7, sevenWithSix.ValidSeconds);
            Assert.AreEqual(6, sevenWithSix.ValidGyroSeconds);
            Assert.AreNotEqual(NX10LunaState.Unsteady, sevenWithSix.State);
            Assert.AreNotEqual(NX10LunaState.NotReady, sevenWithSix.State);
        }

        [Test]
        public void Window_LooksAtTheTenSecondsThatEndSixSecondsBeforeTheAsk()
        {
            NX10LunaGateTracker tracker = LunaGateFeed.Locked(null);
            LunaGateFeed.Seconds(tracker, 180, 20);

            // Asked in second 199, the window is 184 to 193, and all of it is there.
            Assert.AreEqual(10, tracker.Read(199.5).ValidSeconds);

            // Asked in second 205, the window is 190 to 199.
            Assert.AreEqual(10, tracker.Read(205.0).ValidSeconds);

            // Asked in second 210, the window is 195 to 204, and seconds 195 to 199 are there.
            Assert.AreEqual(5, tracker.Read(210.0).ValidSeconds);
        }

        // A baseline of equal seconds has the least spread, 0.1. A gyroscope signal scaled by s moves both rotation
        // features by 2 ln s, so both scores are 2 ln s / 0.1, and the distance is that over the root of 3.
        [TestCase(0.99, -0.201, 0.116, NX10LunaState.Settled)]
        [TestCase(1.02, 0.396, 0.229, NX10LunaState.Neutral)]
        [TestCase(1.05, 0.976, 0.563, NX10LunaState.Flared)]
        public void Window_ScoresRotationAgainstTheBaseline(double gyroScale, double z, double distance, NX10LunaState state)
        {
            NX10LunaGateTracker tracker = LunaGateFeed.Locked(null);
            LunaGateFeed.Seconds(tracker, 180, 10, 30, 30, gyroScale);

            NX10LunaReading reading = tracker.Read(195.0);

            Assert.AreEqual(state, reading.State);
            Assert.AreEqual(string.Empty, reading.NotReadyWhy);
            Assert.AreEqual(10, reading.ValidSeconds);
            Assert.AreEqual(10, reading.ValidGyroSeconds);
            Assert.AreEqual(0f, reading.RateSpread, 1e-6f);
            Assert.AreEqual(z, reading.RotationEnergy, 1e-3);
            Assert.AreEqual(z, reading.RotationTremor, 1e-3);
            Assert.AreEqual(0.0, reading.LinearTremor, 0.01);
            Assert.AreEqual(0.0, reading.Posture, 1e-3);
            Assert.AreEqual(distance, reading.Distance, 1e-3);
            Assert.AreEqual(180, reading.BaselineSeconds);
        }

        [TestCase(0.64, -0.64, 0.64, NX10LunaState.Settled)]
        [TestCase(0.66, -0.66, 0.66, NX10LunaState.Neutral)]
        [TestCase(0.2, 0.1, 0.2, NX10LunaState.Neutral)]
        [TestCase(0.0, 0.75, 0.0, NX10LunaState.Flared)]
        [TestCase(0.0, 0.74, 0.0, NX10LunaState.Neutral)]
        [TestCase(1.39, -1.39, 1.39, NX10LunaState.Neutral)]
        [TestCase(1.41, -1.41, 1.41, NX10LunaState.Flared)]
        [TestCase(-2.0, -2.0, 0.0, NX10LunaState.Flared)]
        public void Classify_WithNoRotationTremor(double linearTremor, double rotationEnergy, double posture, NX10LunaState expected)
        {
            Assert.AreEqual(expected, NX10LunaGateTracker.Classify(linearTremor, rotationEnergy, posture, false, 0.0));
        }

        [Test]
        public void Classify_RotationTremorFlaresFromThreeQuarters_WhereTheWindowHasOne()
        {
            Assert.AreEqual(NX10LunaState.Flared, NX10LunaGateTracker.Classify(0.0, 0.0, 0.0, true, 0.75));
            Assert.AreEqual(NX10LunaState.Settled, NX10LunaGateTracker.Classify(0.0, 0.0, 0.0, true, 0.74));
            Assert.AreEqual(NX10LunaState.Settled, NX10LunaGateTracker.Classify(0.0, 0.0, 0.0, false, 0.75));
        }

        [Test]
        public void Baseline_PartLearnedAndThenLocked_IsKeptOverNewTrackersOnTheSamePath()
        {
            var first = new NX10LunaGateTracker(_baselinePath);
            LunaGateFeed.Seconds(first, 0, 100);
            AssertNotReady(first.Read(100.0), "calibrating", 100);
            first.SaveBaseline();
            Assert.IsTrue(File.Exists(_baselinePath));

            // A new tracker goes on from the 100 seconds, and locks after 80 more.
            var second = new NX10LunaGateTracker(_baselinePath);
            AssertNotReady(second.Read(500.0), "calibrating", 100);
            LunaGateFeed.Seconds(second, 500, 80);
            AssertNotReady(second.Read(580.0), "warm_up", 180);

            // A baseline that was loaded locked counts as locked at the first second that the tracker is given.
            var third = new NX10LunaGateTracker(_baselinePath);
            AssertNotReady(third.Read(1000.0), "warm_up", 180);
            LunaGateFeed.Seconds(third, 1000, 10, 30, 30, 0.99);
            AssertNotReady(third.Read(1014.99), "warm_up", 180);

            // The means and the spreads came with it: 2 ln 0.99 / 0.1 = -0.201.
            NX10LunaReading reading = third.Read(1015.0);
            Assert.AreEqual(NX10LunaState.Settled, reading.State);
            Assert.AreEqual(10, reading.ValidSeconds);
            Assert.AreEqual(-0.201, reading.RotationEnergy, 1e-3);
            Assert.AreEqual(-0.201, reading.RotationTremor, 1e-3);
            Assert.AreEqual(0.0, reading.LinearTremor, 0.01);
            Assert.AreEqual(0.0, reading.Posture, 1e-3);
        }

        [Test]
        public void Baseline_FileOfRubbishOrOfAnotherVersion_CountsAsNone()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_baselinePath));
            File.WriteAllText(_baselinePath, "{rubbish");

            NX10LunaGateTracker tracker = null;
            Assert.DoesNotThrow(() => tracker = new NX10LunaGateTracker(_baselinePath));
            AssertNotReady(tracker.Read(0.0), "calibrating", 0);

            LunaGateFeed.Seconds(tracker, 0, 10);
            AssertNotReady(tracker.Read(10.0), "calibrating", 10);
            tracker.SaveBaseline();
            AssertNotReady(new NX10LunaGateTracker(_baselinePath).Read(0.0), "calibrating", 10);

            string json = File.ReadAllText(_baselinePath);
            StringAssert.Contains("\"version\":1,", json);
            File.WriteAllText(_baselinePath, json.Replace("\"version\":1,", "\"version\":2,"));
            AssertNotReady(new NX10LunaGateTracker(_baselinePath).Read(0.0), "calibrating", 0);
        }

        [Test]
        public void ResetBaseline_LeavesNoFile_AndStartsFromNothing()
        {
            NX10LunaGateTracker tracker = LunaGateFeed.Locked(_baselinePath);
            LunaGateFeed.Seconds(tracker, 180, 10);
            Assert.IsTrue(File.Exists(_baselinePath));
            Assert.AreEqual(10, tracker.Read(195.0).ValidSeconds);

            tracker.ResetBaseline();

            Assert.IsFalse(File.Exists(_baselinePath));
            AssertNotReady(tracker.Read(195.0), "calibrating", 0);

            // Nothing is left to write, and learning starts again.
            tracker.SaveBaseline();
            Assert.IsFalse(File.Exists(_baselinePath));
            LunaGateFeed.Seconds(tracker, 196, 2);
            AssertNotReady(tracker.Read(198.0), "calibrating", 2);
        }

        [Test]
        public void ResetSessionState_EmptiesTheSeconds_AndKeepsTheBaseline()
        {
            NX10LunaGateTracker tracker = LunaGateFeed.Locked(null);
            List<NX10LunaSecond> ended = LunaGateFeed.Capture(tracker);
            LunaGateFeed.Seconds(tracker, 180, 10);
            Assert.AreEqual(10, tracker.Read(195.0).ValidSeconds);
            Assert.AreEqual(10, ended.Count);

            // Second 195 is open when the session is reset.
            LunaGateFeed.Second(tracker, 195);
            tracker.ResetSessionState();

            NX10LunaReading after = tracker.Read(196.0);
            Assert.AreEqual(10, ended.Count, "the open second was dropped");
            Assert.AreEqual(NX10LunaState.Unsteady, after.State);
            Assert.AreEqual(0, after.ValidSeconds);
            Assert.AreEqual(180, after.BaselineSeconds);
        }

        [Test]
        public void OnPause_DropsTheOpenSecond_AndSavesWhatChanged()
        {
            var tracker = new NX10LunaGateTracker(_baselinePath);
            List<NX10LunaSecond> ended = LunaGateFeed.Capture(tracker);

            // Seconds 0 and 1 ended, and second 2 is open.
            LunaGateFeed.Seconds(tracker, 0, 3);
            Assert.AreEqual(2, ended.Count);
            Assert.IsFalse(File.Exists(_baselinePath));

            tracker.OnPause();
            Assert.IsTrue(File.Exists(_baselinePath));
            AssertNotReady(new NX10LunaGateTracker(_baselinePath).Read(0.0), "calibrating", 2);

            AssertNotReady(tracker.Read(10.0), "calibrating", 2);
            Assert.AreEqual(2, ended.Count, "the open second was dropped");

            // Nothing changed since the last write, so a pause and a save write nothing.
            File.Delete(_baselinePath);
            tracker.OnPause();
            tracker.SaveBaseline();
            Assert.IsFalse(File.Exists(_baselinePath));
        }
    }
}
