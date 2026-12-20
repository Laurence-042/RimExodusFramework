#if RIMWORLD_1_7
using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using HarmonyLib;
using Verse;
using Waylith.Graphics.Meshes;

namespace RimExodus.Maps
{
    /// <summary>Temporary main-thread measurements for the plans sharing this instance.</summary>
    public sealed class SnowMeshProbe
    {
        internal sealed class Counter
        {
            internal long Calls, Ticks, Peak, Bytes;

            internal void Report(StringBuilder log, string name)
            {
                double ms = Ticks * 1000.0 / Stopwatch.Frequency;
                log.Append("  ").Append(name).Append(": calls=").Append(Calls)
                    .Append(" total=").Append(ms.ToString("F3", CultureInfo.InvariantCulture)).Append("ms")
                    .Append(" avg=").Append((Calls == 0 ? 0 : ms * 1000 / Calls).ToString("F2", CultureInfo.InvariantCulture)).Append("us")
                    .Append(" max=").Append((Peak * 1000.0 / Stopwatch.Frequency).ToString("F3", CultureInfo.InvariantCulture)).Append("ms")
                    .Append(" managedBytes=").Append(Bytes);
                Calls = Ticks = Peak = Bytes = 0;
            }
        }

        // No per-call object, delegate or formatted string on the render path.
        internal readonly struct Sample : IDisposable
        {
            private readonly Counter counter;
            private readonly long start, bytes;

            internal Sample(Counter counter)
            {
                this.counter = counter;
                bytes = counter == null ? 0 : GC.GetAllocatedBytesForCurrentThread();
                start = counter == null ? 0 : Stopwatch.GetTimestamp();
            }

            public void Dispose()
            {
                if (counter == null) return;
                long elapsed = Stopwatch.GetTimestamp() - start;
                counter.Bytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
                counter.Calls++;
                counter.Ticks += elapsed;
                counter.Peak = Math.Max(counter.Peak, elapsed);
            }
        }

        private readonly Counter regenerate = new(), clone = new();
        internal readonly Counter Clip = new(), ColorUpdate = new();
        internal long Hits, Cold, SourceChanged, VersionChanged, PhaseChanged;
        private long nativeBufferBytes;

        [HarmonyPatch(typeof(SectionLayer_Snow), nameof(SectionLayer_Snow.Regenerate))]
        private static class RegeneratePatch
        {
            [HarmonyPriority(Priority.Last)]
            private static void Prefix(out Sample __state)
                => __state = new Sample(MapRenderScope.Current?.SnowProbe?.regenerate);

            [HarmonyPriority(Priority.First)]
            private static void Postfix(bool __runOriginal, Sample __state)
            {
                if (__runOriginal) __state.Dispose();
            }
        }

        internal CpuMeshData Clone(CpuMeshData source)
        {
            var sample = new Sample(clone);
            var data = source.Clone();
            sample.Dispose();
            // Clone allocates fresh native buffers. Count capacity before clipping shrinks the index range.
            nativeBufferBytes += data.GetIndexBuffer().CapacityBytes;
            for (int i = 0; i < data.Layout.StreamCount; i++)
                nativeBufferBytes += data.GetVertexStream(i).CapacityBytes;
            return data;
        }

        /// <summary>Append one window of snow measurements. Clone is included in Clip.</summary>
        public void AppendAndReset(StringBuilder log)
        {
            long misses = Cold + SourceChanged + VersionChanged + PhaseChanged;
            long lookups = Hits + misses;
            long bypass = Clip.Calls - lookups;
            regenerate.Report(log, "SnowRegenerate");
            log.AppendLine();
            Clip.Report(log, "REFSnowClip");
            log.AppendLine();
            clone.Report(log, "REFSnowClone");
            log.Append(" nativeBufferBytes=").Append(nativeBufferBytes).AppendLine();
            ColorUpdate.Report(log, "REFSnowColorUpdate");
            log.AppendLine();
            log.Append("  REFSnowCache: hits=").Append(Hits).Append(" misses=").Append(misses)
                .Append(" hitRate=").Append(lookups == 0 ? "n/a" : (100.0 * Hits / lookups).ToString("F2", CultureInfo.InvariantCulture) + "%")
                .Append(" bypass=").Append(bypass).Append(" cold=").Append(Cold)
                .Append(" sourceChanged=").Append(SourceChanged).Append(" versionChanged=").Append(VersionChanged)
                .Append(" phaseChanged=").Append(PhaseChanged).AppendLine();
            Hits = Cold = SourceChanged = VersionChanged = PhaseChanged = nativeBufferBytes = 0;
        }
    }
}
#endif
