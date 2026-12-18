using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NUnit.Framework;

namespace NX10Legacy.Tests
{
    /// <summary>
    /// Runs a text file of samples and asks through a tracker, and writes what the tracker made of them.
    ///
    /// In: a line for each sample or ask, in the order of time: t,kind,x,y,z. The kind is a for an accelerometer
    /// sample, g for a gyroscope sample, q for an ask and r for a new session; the three numbers are empty for q and r.
    /// A line that starts with # is skipped. Numbers are written with a point.
    ///
    /// Out: a line second,number,accelerometer count,gyroscope count,accelerometer-valid,gyroscope-valid,f_lt,f_re,f_rt
    /// for each second that ended, with a feature left empty where the second has none, and a line ask,t followed by
    /// the reading's fields for each ask.
    /// </summary>
    internal static class LunaGateReplay
    {
        internal const string InVariable = "LUNA_REPLAY_IN";
        internal const string OutVariable = "LUNA_REPLAY_OUT";

        private static readonly string[] AskFields =
        {
            "luna_state", "luna_not_ready_why", "luna_valid_seconds", "luna_valid_gyro_seconds", "luna_rate_spread",
            "luna_z_lt", "luna_z_re", "luna_z_rt", "luna_z_post", "luna_distance", "luna_baseline_seconds"
        };

        internal static void Run(string inPath, string outPath)
        {
            var tracker = new NX10LunaGateTracker();

            using (var reader = new StreamReader(inPath))
            using (var writer = new StreamWriter(outPath, false))
            {
                tracker.SecondEnded = ended => writer.WriteLine(SecondLine(ended));

                string line;
                int lineNumber = 0;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNumber++;
                    line = line.Trim();
                    if (line.Length == 0 || line[0] == '#')
                        continue;

                    string[] parts = line.Split(',');
                    if (parts.Length < 2)
                        throw new FormatException("line " + lineNumber + ": " + line);

                    double time = double.Parse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture);
                    switch (parts[1].Trim())
                    {
                        case "a":
                            tracker.AddAccel(time, Number(parts, 2), Number(parts, 3), Number(parts, 4));
                            break;
                        case "g":
                            tracker.AddGyro(time, Number(parts, 2), Number(parts, 3), Number(parts, 4));
                            break;
                        case "q":
                            writer.WriteLine(AskLine(parts[0].Trim(), tracker.Read(time)));
                            break;
                        case "r":
                            tracker.ResetSessionState();
                            break;
                        default:
                            throw new FormatException("line " + lineNumber + ": " + line);
                    }
                }
            }
        }

        private static float Number(string[] parts, int index)
        {
            return float.Parse(parts[index], NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static string SecondLine(NX10LunaSecond ended)
        {
            var line = new StringBuilder("second");
            line.Append(',').Append(ended.Number.ToString(CultureInfo.InvariantCulture));
            line.Append(',').Append(ended.AccelCount.ToString(CultureInfo.InvariantCulture));
            line.Append(',').Append(ended.GyroCount.ToString(CultureInfo.InvariantCulture));
            line.Append(',').Append(ended.AccelValid ? '1' : '0');
            line.Append(',').Append(ended.GyroValid ? '1' : '0');
            line.Append(',').Append(ended.AccelCount > 0 ? Text(ended.LinearTremor) : string.Empty);
            line.Append(',').Append(ended.GyroCount > 0 ? Text(ended.RotationEnergy) : string.Empty);
            line.Append(',').Append(ended.HasRotationTremor ? Text(ended.RotationTremor) : string.Empty);
            return line.ToString();
        }

        private static string AskLine(string time, NX10LunaReading reading)
        {
            Dictionary<string, object> fields = NX10AdAnswer
                .NoResult(NX10AdAnswerReason.Model, NX10LunaGateMode.LogOnly, reading)
                .ToEventFields();

            var line = new StringBuilder("ask");
            line.Append(',').Append(time);
            foreach (string key in AskFields)
            {
                line.Append(',').Append(Convert.ToString(fields[key], CultureInfo.InvariantCulture));
            }

            return line.ToString();
        }

        private static string Text(double value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }
    }

    public class LunaGateReplayTests
    {
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "nx10_luna_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }

        private static string Text(double value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static double Parsed(string text)
        {
            return double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        [Test]
        public void Replay_WritesEachSecondThatEnded_AndEachAsk()
        {
            var input = new StringBuilder();
            input.AppendLine("# second 5: 30 samples of each sensor, the gyroscope a 10 Hz tone of 0.2 on a level of 2");
            for (int i = 0; i < 30; i++)
            {
                double phase = i / 30.0;
                double sway = 0.5 * Math.Sin(LunaGateFeed.TwoPi * 5.0 * phase);
                double rate = 2.0 + 0.2 * Math.Cos(LunaGateFeed.TwoPi * 10.0 * phase);
                input.AppendLine(Text(5.0 + phase) + ",a," + Text(sway) + ",0,9.81");
                input.AppendLine(Text(5.0 + phase) + ",g," + Text(rate) + ",0,0");
            }
            input.AppendLine("6.25,q,,,");
            input.AppendLine();
            input.AppendLine("6.5,r,,,");
            input.AppendLine("# second 7: a gyroscope alone, at rest");
            input.AppendLine("7.1,g,0,0,0");
            input.AppendLine("7.2,g,0,0,0");
            input.AppendLine("7.3,g,0,0,0");
            input.AppendLine("8.0,q,,,");
            input.AppendLine("8.5,a,0,0,9.81");

            string inPath = Path.Combine(_tempDir, "in.csv");
            string outPath = Path.Combine(_tempDir, "out.csv");
            File.WriteAllText(inPath, input.ToString());

            LunaGateReplay.Run(inPath, outPath);

            // Second 8 never ends, so it has no line.
            string[] lines = File.ReadAllLines(outPath);
            Assert.AreEqual(4, lines.Length);

            // The tone: ln 0.01 = -4.60517 and ln 4.02 = 1.39128.
            string[] tone = lines[0].Split(',');
            Assert.AreEqual(9, tone.Length);
            Assert.AreEqual("second,5,30,30,1,1", string.Join(",", tone, 0, 6));
            Assert.Less(Parsed(tone[6]), 0.0);
            Assert.AreEqual(1.39128, Parsed(tone[7]), 1e-4);
            Assert.AreEqual(-4.60517, Parsed(tone[8]), 1e-4);

            Assert.AreEqual("ask,6.25,not_ready,calibrating,0,0,0,0,0,0,0,0,1", lines[1]);

            // A gyroscope at rest: its mean square is held at 1e-9, ln 1e-9 = -20.72327, and it has no band power.
            string[] rest = lines[2].Split(',');
            Assert.AreEqual(9, rest.Length);
            Assert.AreEqual("second,7,0,3,0,0,", string.Join(",", rest, 0, 7));
            Assert.AreEqual(-20.72327, Parsed(rest[7]), 1e-4);
            Assert.AreEqual(string.Empty, rest[8]);

            Assert.AreEqual("ask,8.0,not_ready,calibrating,0,0,0,0,0,0,0,0,1", lines[3]);
        }

        [Test]
        public void Replay_RunsOnTheFilesThatTheEnvironmentNames()
        {
            string inPath = Environment.GetEnvironmentVariable(LunaGateReplay.InVariable);
            string outPath = Environment.GetEnvironmentVariable(LunaGateReplay.OutVariable);
            if (string.IsNullOrEmpty(inPath) || string.IsNullOrEmpty(outPath))
                return;

            LunaGateReplay.Run(inPath, outPath);

            Assert.IsTrue(File.Exists(outPath));
        }
    }
}
