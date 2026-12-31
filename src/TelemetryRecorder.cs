using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Profiling;

namespace RuntimeWeldPrototype
{
    internal static class TelemetryRecorder
    {
        private enum CapturePhase
        {
            Idle,
            Warmup,
            Measuring
        }

        private const double WarmupSeconds = 5.0;
        private const double MeasurementSeconds = 20.0;
        private const double LiveWindowSeconds = 1.0;
        private const string CsvHeader =
            "timestamp_utc,flight_session,vessel_id,vessel_name,mode,duration_s,logical_parts,rigidbodies,attachment_joints,total_mass_tonnes,avg_fps,mean_frame_ms,p95_frame_ms,p99_frame_ms,target_fixed_steps_per_s,actual_fixed_steps_per_s,simulation_rate,managed_flight_integrator_ms_per_step,managed_flight_integrator_total_ms,gc0_collections,mono_memory_delta_mb,valid,notes";

        private static readonly long Frequency = Stopwatch.Frequency;
        private static Guid flightSession = Guid.NewGuid();
        private static readonly List<double> FrameTimes = new List<double>(4096);

        private static CapturePhase phase;
        private static Vessel vessel;
        private static Guid vesselId;
        private static string capturedVesselName;
        private static string mode;
        private static int startPartCount;
        private static int startBodyCount;
        private static int startJointCount;
        private static float startMass;
        private static long phaseStartTicks;
        private static long measureStartTicks;
        private static long lastFrameTicks;
        private static double startUniversalTime;
        private static int fixedSteps;
        private static long flightIntegratorTicks;
        private static int flightIntegratorCalls;
        private static int startGc0;
        private static long startMonoMemory;
        private static bool valid;
        private static string invalidReason;

        private static long liveWindowStartTicks;
        private static double liveUniversalTimeStart;
        private static int liveFrames;
        private static int liveFixedSteps;
        private static double liveFrameSeconds;

        internal static float LiveFps { get; private set; }
        internal static float LiveMeanFrameMs { get; private set; }
        internal static float LiveFixedStepsPerSecond { get; private set; }
        internal static float LiveSimulationRate { get; private set; }
        internal static float TargetFixedStepsPerSecond
        {
            get { return TimeWarp.fixedDeltaTime > 0f ? 1f / TimeWarp.fixedDeltaTime : 0f; }
        }
        internal static string LastSummary { get; private set; }
        internal static string LastCsvPath { get; private set; }

        internal static bool IsBusy
        {
            get { return phase != CapturePhase.Idle; }
        }

        internal static void ResetForFlightScene()
        {
            flightSession = Guid.NewGuid();
            phase = CapturePhase.Idle;
            vessel = null;
            vesselId = Guid.Empty;
            capturedVesselName = null;
            mode = null;
            startPartCount = 0;
            startBodyCount = 0;
            startJointCount = 0;
            startMass = 0f;
            phaseStartTicks = 0L;
            measureStartTicks = 0L;
            lastFrameTicks = 0L;
            startUniversalTime = 0.0;
            fixedSteps = 0;
            flightIntegratorTicks = 0L;
            flightIntegratorCalls = 0;
            startGc0 = 0;
            startMonoMemory = 0L;
            valid = false;
            invalidReason = null;
            FrameTimes.Clear();

            liveWindowStartTicks = 0L;
            liveUniversalTimeStart = 0.0;
            liveFrames = 0;
            liveFixedSteps = 0;
            liveFrameSeconds = 0.0;
            lastLiveFrameTicks = 0L;
            LiveFps = 0f;
            LiveMeanFrameMs = 0f;
            LiveFixedStepsPerSecond = 0f;
            LiveSimulationRate = 0f;
            LastSummary = null;
            LastCsvPath = null;
        }

        internal static string StatusText
        {
            get
            {
                if (phase == CapturePhase.Warmup)
                {
                    return "Benchmark warmup: " + Math.Max(0.0, WarmupSeconds - ElapsedSeconds(phaseStartTicks)).ToString("0.0", CultureInfo.InvariantCulture) + "s";
                }

                if (phase == CapturePhase.Measuring)
                {
                    return "Recording " + mode + ": " + Math.Max(0.0, MeasurementSeconds - ElapsedSeconds(measureStartTicks)).ToString("0.0", CultureInfo.InvariantCulture) + "s";
                }

                return LastSummary ?? "No benchmark captured this flight.";
            }
        }

        internal static bool Start(Vessel activeVessel, out string rejection)
        {
            if (IsBusy)
            {
                rejection = "A benchmark is already running.";
                return false;
            }

            if (activeVessel == null || activeVessel.rootPart == null || activeVessel.packed)
            {
                rejection = "The active vessel must be loaded and off rails.";
                return false;
            }

            if (Math.Abs(TimeWarp.CurrentRate - 1f) > 0.01f)
            {
                rejection = "Return to 1x time before benchmarking.";
                return false;
            }

            WeldedVesselState weldState = WeldRegistry.Get(activeVessel);
            if (weldState != null && weldState.Invalidated)
            {
                rejection = "Reload or reweld after the topology change before benchmarking.";
                return false;
            }

            vessel = activeVessel;
            vesselId = activeVessel.id;
            capturedVesselName = activeVessel.vesselName ?? "Unknown";
            mode = WeldRegistry.IsWelded(activeVessel) ? "WELDED" : "UNWELDED";
            startPartCount = activeVessel.parts.Count;
            startBodyCount = CountPhysicalBodies(activeVessel);
            if (startBodyCount != CountCachedBodies(activeVessel))
            {
                rejection = "Rigidbody cache mismatch. Wait for topology to settle or reload.";
                return false;
            }
            startJointCount = CountAttachmentJoints(activeVessel);
            startMass = GetLogicalMass(activeVessel);
            phase = CapturePhase.Warmup;
            phaseStartTicks = Stopwatch.GetTimestamp();
            lastFrameTicks = 0L;
            valid = true;
            invalidReason = String.Empty;
            rejection = null;
            return true;
        }

        internal static void UpdateFrame(Vessel activeVessel)
        {
            long now = Stopwatch.GetTimestamp();
            UpdateLiveMetrics(now);

            if (phase == CapturePhase.Idle)
            {
                return;
            }

            ValidateCaptureState(activeVessel);

            if (phase == CapturePhase.Warmup)
            {
                if (ElapsedSeconds(phaseStartTicks, now) >= WarmupSeconds)
                {
                    BeginMeasurement(now);
                }

                return;
            }

            if (lastFrameTicks != 0L)
            {
                FrameTimes.Add((double)(now - lastFrameTicks) / Frequency);
            }

            lastFrameTicks = now;

            if (ElapsedSeconds(measureStartTicks, now) >= MeasurementSeconds)
            {
                Finish(now);
            }
        }

        internal static void FixedStep(Vessel activeVessel)
        {
            liveFixedSteps++;
            if (phase == CapturePhase.Measuring && activeVessel != null && activeVessel.id == vesselId)
            {
                fixedSteps++;
            }
        }

        internal static bool ShouldTimeFlightIntegrator(Vessel candidate)
        {
            return phase == CapturePhase.Measuring && candidate != null && candidate.id == vesselId;
        }

        internal static void RecordFlightIntegratorTicks(Vessel candidate, long ticks)
        {
            if (ShouldTimeFlightIntegrator(candidate))
            {
                flightIntegratorTicks += ticks;
                flightIntegratorCalls++;
            }
        }

        private static void BeginMeasurement(long now)
        {
            FrameTimes.Clear();
            fixedSteps = 0;
            flightIntegratorTicks = 0L;
            flightIntegratorCalls = 0;
            startUniversalTime = Planetarium.GetUniversalTime();
            startGc0 = GC.CollectionCount(0);
            startMonoMemory = Profiler.GetMonoUsedSizeLong();
            measureStartTicks = now;
            lastFrameTicks = now;
            phase = CapturePhase.Measuring;
        }

        private static void ValidateCaptureState(Vessel activeVessel)
        {
            if (!valid)
            {
                return;
            }

            if (activeVessel == null || activeVessel.id != vesselId)
            {
                Invalidate("active vessel changed");
                return;
            }

            if (activeVessel.packed)
            {
                Invalidate("vessel went on rails");
                return;
            }

            if (Math.Abs(TimeWarp.CurrentRate - 1f) > 0.01f)
            {
                Invalidate("time rate changed from 1x");
                return;
            }

            if (FlightDriver.Pause || Time.timeScale <= 0f)
            {
                Invalidate("simulation paused");
                return;
            }

            string currentMode = WeldRegistry.IsWelded(activeVessel) ? "WELDED" : "UNWELDED";
            if (currentMode != mode)
            {
                Invalidate("weld state changed during capture");
                return;
            }

            if (activeVessel.parts.Count != startPartCount ||
                CountCachedBodies(activeVessel) != startBodyCount ||
                CountAttachmentJoints(activeVessel) != startJointCount)
            {
                Invalidate("part, Rigidbody, or joint count changed");
            }
        }

        private static void Invalidate(string reason)
        {
            valid = false;
            invalidReason = reason;
        }

        private static void Finish(long now)
        {
            try
            {
                // Cross-check Unity at both boundaries without native component
                // lookups on every part in every measured frame.
                if (valid && vessel != null && CountPhysicalBodies(vessel) != startBodyCount)
                {
                    Invalidate("actual Rigidbody count changed");
                }

                double duration = ElapsedSeconds(measureStartTicks, now);
                double universalTimeDelta = Planetarium.GetUniversalTime() - startUniversalTime;
                double averageFps = duration > 0.0 ? FrameTimes.Count / duration : 0.0;
                double totalFrameSeconds = 0.0;
                for (int i = 0; i < FrameTimes.Count; i++)
                {
                    totalFrameSeconds += FrameTimes[i];
                }

                double meanFrameMs = FrameTimes.Count > 0 ? totalFrameSeconds * 1000.0 / FrameTimes.Count : 0.0;
                List<double> sorted = new List<double>(FrameTimes);
                sorted.Sort();
                double p95FrameMs = Percentile(sorted, 0.95) * 1000.0;
                double p99FrameMs = Percentile(sorted, 0.99) * 1000.0;
                double fixedStepsPerSecond = duration > 0.0 ? fixedSteps / duration : 0.0;
                double targetFixedStepsPerSecond = TimeWarp.fixedDeltaTime > 0f ? 1.0 / TimeWarp.fixedDeltaTime : 0.0;
                double simulationRate = duration > 0.0 ? universalTimeDelta / duration : 0.0;
                double fiTotalMs = (double)flightIntegratorTicks * 1000.0 / Frequency;
                double fiPerStepMs = flightIntegratorCalls > 0 ? fiTotalMs / flightIntegratorCalls : 0.0;
                int gc0Collections = GC.CollectionCount(0) - startGc0;
                double monoMemoryDeltaMb = (Profiler.GetMonoUsedSizeLong() - startMonoMemory) / (1024.0 * 1024.0);

                string vesselName = vessel != null && !String.IsNullOrEmpty(vessel.vesselName)
                    ? vessel.vesselName
                    : (capturedVesselName ?? "Unknown");
                string notes = valid ? String.Empty : invalidReason;
                string timestamp = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                string csvPath = GetCsvPath();
                string csvLine = BuildCsvLine(
                    timestamp, flightSession.ToString("N"), vesselId.ToString("N"), vesselName, mode,
                    duration, startPartCount, startBodyCount, startJointCount, startMass,
                    averageFps, meanFrameMs, p95FrameMs, p99FrameMs, targetFixedStepsPerSecond, fixedStepsPerSecond,
                    simulationRate, fiPerStepMs, fiTotalMs, gc0Collections, monoMemoryDeltaMb,
                    valid, notes);

                try
                {
                    string directory = Path.GetDirectoryName(csvPath);
                    if (!Directory.Exists(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    bool writeHeader = !File.Exists(csvPath) || new FileInfo(csvPath).Length == 0L;
                    using (StreamWriter writer = new StreamWriter(csvPath, true, Encoding.UTF8))
                    {
                        if (writeHeader)
                        {
                            writer.WriteLine(CsvHeader);
                        }

                        writer.WriteLine(csvLine);
                    }

                    LastCsvPath = csvPath;
                }
                catch (Exception exception)
                {
                    valid = false;
                    notes = "CSV write failed: " + exception.Message;
                    UnityEngine.Debug.LogException(exception);
                }

                LastSummary = mode + " — " +
                    averageFps.ToString("0.0", CultureInfo.InvariantCulture) + " FPS, " +
                    p95FrameMs.ToString("0.0", CultureInfo.InvariantCulture) + "ms p95, " +
                    fixedStepsPerSecond.ToString("0.0", CultureInfo.InvariantCulture) + " fixed/s, " +
                    simulationRate.ToString("0.000", CultureInfo.InvariantCulture) + "x sim" +
                    (valid ? String.Empty : " (INVALID: " + notes + ")");

                string benchmarkMsg = LastSummary +
                    "; parts=" + startPartCount +
                    "; bodies=" + startBodyCount +
                    "; joints=" + startJointCount +
                    "; meanFrameMs=" + meanFrameMs.ToString("0.000", CultureInfo.InvariantCulture) +
                    "; p99FrameMs=" + p99FrameMs.ToString("0.000", CultureInfo.InvariantCulture) +
                    "; managedFI=" + fiPerStepMs.ToString("0.000", CultureInfo.InvariantCulture) + "ms/step" +
                    "; gc0=" + gc0Collections +
                    "; csv=" + csvPath;
                UnityEngine.Debug.Log("[RuntimeWeld][Benchmark] " + benchmarkMsg);
                BackgroundLogger.Log("BENCHMARK", benchmarkMsg);
            }
            finally
            {
                phase = CapturePhase.Idle;
                vessel = null;
                lastFrameTicks = 0L;
            }
        }

        private static void UpdateLiveMetrics(long now)
        {
            if (liveWindowStartTicks == 0L)
            {
                liveWindowStartTicks = now;
                liveUniversalTimeStart = Planetarium.GetUniversalTime();
                return;
            }

            double frameSeconds = (double)(now - lastLiveFrameTicks) / Frequency;
            if (lastLiveFrameTicks != 0L && frameSeconds > 0.0)
            {
                liveFrames++;
                liveFrameSeconds += frameSeconds;
            }

            lastLiveFrameTicks = now;
            double windowSeconds = ElapsedSeconds(liveWindowStartTicks, now);
            if (windowSeconds >= LiveWindowSeconds)
            {
                LiveFps = windowSeconds > 0.0 ? (float)(liveFrames / windowSeconds) : 0f;
                LiveMeanFrameMs = liveFrames > 0 ? (float)(liveFrameSeconds * 1000.0 / liveFrames) : 0f;
                LiveFixedStepsPerSecond = windowSeconds > 0.0 ? (float)(liveFixedSteps / windowSeconds) : 0f;
                LiveSimulationRate = windowSeconds > 0.0
                    ? (float)((Planetarium.GetUniversalTime() - liveUniversalTimeStart) / windowSeconds)
                    : 0f;

                liveWindowStartTicks = now;
                liveUniversalTimeStart = Planetarium.GetUniversalTime();
                liveFrames = 0;
                liveFixedSteps = 0;
                liveFrameSeconds = 0.0;
            }
        }

        private static long lastLiveFrameTicks;

        private static double Percentile(List<double> sortedValues, double percentile)
        {
            if (sortedValues.Count == 0)
            {
                return 0.0;
            }

            int index = (int)Math.Ceiling(percentile * sortedValues.Count) - 1;
            index = Math.Max(0, Math.Min(index, sortedValues.Count - 1));
            return sortedValues[index];
        }

        private static string GetCsvPath()
        {
            return Path.Combine(
                RuntimeWeldSettings.PluginDataDirectory,
                "benchmark-summary.csv");
        }

        private static string BuildCsvLine(
            string timestamp, string session, string id, string vesselName, string captureMode,
            double duration, int parts, int bodies, int joints, float mass,
            double averageFps, double meanFrameMs, double p95FrameMs, double p99FrameMs,
            double targetFixedStepsPerSecond, double fixedStepsPerSecond, double simulationRate, double fiPerStepMs,
            double fiTotalMs, int gc0Collections, double monoMemoryDeltaMb, bool isValid, string notes)
        {
            object[] values =
            {
                timestamp, session, id, vesselName, captureMode,
                duration, parts, bodies, joints, mass,
                averageFps, meanFrameMs, p95FrameMs, p99FrameMs,
                targetFixedStepsPerSecond, fixedStepsPerSecond, simulationRate, fiPerStepMs, fiTotalMs,
                gc0Collections, monoMemoryDeltaMb, isValid, notes
            };

            StringBuilder builder = new StringBuilder(512);
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                IFormattable formattable = values[i] as IFormattable;
                string value = formattable != null
                    ? formattable.ToString(null, CultureInfo.InvariantCulture)
                    : Convert.ToString(values[i], CultureInfo.InvariantCulture);
                builder.Append(EscapeCsv(value));
            }

            return builder.ToString();
        }

        private static string EscapeCsv(string value)
        {
            if (value == null)
            {
                return String.Empty;
            }

            if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0)
            {
                return value;
            }

            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        private static double ElapsedSeconds(long startTicks)
        {
            return ElapsedSeconds(startTicks, Stopwatch.GetTimestamp());
        }

        private static double ElapsedSeconds(long startTicks, long endTicks)
        {
            return (double)(endTicks - startTicks) / Frequency;
        }

        private static int CountCachedBodies(Vessel candidate)
        {
            int count = 0;
            for (int i = 0; i < candidate.parts.Count; i++)
            {
                if (candidate.parts[i].rb != null) count++;
            }

            return count;
        }

        internal static int CountPhysicalBodies(Vessel candidate)
        {
            int count = 0;
            for (int i = 0; i < candidate.parts.Count; i++)
            {
                if (candidate.parts[i].GetComponent<Rigidbody>() != null)
                {
                    count++;
                }
            }

            return count;
        }

        internal static int CountAttachmentJoints(Vessel candidate)
        {
            int count = 0;
            for (int i = 0; i < candidate.parts.Count; i++)
            {
                if (candidate.parts[i].attachJoint != null)
                {
                    count++;
                }
            }

            return count;
        }

        private static float GetLogicalMass(Vessel candidate)
        {
            float mass = 0f;
            for (int i = 0; i < candidate.parts.Count; i++)
            {
                mass += candidate.parts[i].mass + candidate.parts[i].resourceMass;
            }

            return mass;
        }
    }
}
