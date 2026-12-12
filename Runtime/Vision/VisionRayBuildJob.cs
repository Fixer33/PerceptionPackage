using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// Turns the candidates of the scan job into rays (design 7.0), after it and before the <c>RaycastCommand</c> batch, on a worker thread:
    /// one ray per candidate point from the viewer's eye to the point, written compactly to <see cref="Commands"/> from <see cref="Offset"/>
    /// on (the slots before it hold the follow-up rays the main thread filled). The viewers are taken in batch order; once the rays written
    /// would pass <see cref="Limit"/> the viewer is left out (<see cref="Accepted"/> = 0: the world defers it to the next tick), except the
    /// first one with rays, which fits unless the follow-up rays took the whole budget (<see cref="Limit"/> = 0); a viewer without rays always fits. The unused tail of <see cref="Commands"/> gets harmless rays (empty layer mask, a hair long).
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    internal struct VisionRayBuildJob : IJob
    {
        [ReadOnly] public NativeArray<ViewerData> Viewers;
        [ReadOnly] public NativeArray<VisionCandidate> Candidates;
        [ReadOnly] public NativeArray<int> Counts;
        public NativeArray<RaycastCommand> Commands;

        /// <summary>For ray i of this job (command <see cref="Offset"/> + i): the index into <see cref="Candidates"/> it was made from.</summary>
        public NativeArray<int> RayCandidate;

        public NativeArray<byte> Accepted;

        /// <summary>[0] = rays written.</summary>
        public NativeArray<int> RayTotal;

        /// <summary>A command with the physics scene and query flags set; this job only fills in origin, direction, distance and layer mask.</summary>
        public RaycastCommand Template;

        public int ViewerCount;
        public int PointCount;
        public int Offset;
        public int Limit;

        public void Execute()
        {
            int written = 0;
            int capacity = Commands.Length - Offset;
            for (int v = 0; v < ViewerCount; v++)
            {
                long start = (long)v * PointCount;
                int count = Counts[v];
                int eligible = 0;
                for (int k = 0; k < count; k++)
                {
                    if (Candidates[(int)(start + k)].Point < VisionTargetLos.MaxPoints)
                        eligible++;
                }

                // A viewer with no ray always fits. The first one with rays fits whatever it needs, unless the follow-up rays took the whole
                // budget: then new scans wait, or a budget smaller than one viewer's follow-up chain would grow the follow-up queue forever.
                bool overBudget = written + eligible > Limit && (written > 0 || Limit == 0);
                if (eligible > 0 && (overBudget || written + eligible > capacity))
                {
                    Accepted[v] = 0;
                    continue;
                }

                Accepted[v] = 1;
                ViewerData viewer = Viewers[v];
                for (int k = 0; k < count; k++)
                {
                    int candidateIndex = (int)(start + k);
                    VisionCandidate candidate = Candidates[candidateIndex];
                    if (candidate.Point >= VisionTargetLos.MaxPoints)
                        continue;

                    float3 offset = candidate.Position - viewer.Eye;
                    float distance = candidate.Distance;
                    float3 direction = distance > 1e-4f ? offset / distance : new float3(0f, 0f, 1f);

                    RaycastCommand command = Template;
                    command.from = viewer.Eye;
                    command.direction = direction;
                    command.distance = math.max(distance, 1e-3f);
                    QueryParameters query = command.queryParameters;
                    query.layerMask = viewer.RayMask;
                    command.queryParameters = query;

                    Commands[Offset + written] = command;
                    RayCandidate[written] = candidateIndex;
                    written++;
                }
            }

            RayTotal[0] = written;

            RaycastCommand idle = Template;
            idle.from = float3.zero;
            idle.direction = new float3(0f, 0f, 1f);
            idle.distance = 1e-3f;
            QueryParameters idleQuery = idle.queryParameters;
            idleQuery.layerMask = 0;
            idle.queryParameters = idleQuery;
            for (int i = Offset + written; i < Commands.Length; i++)
                Commands[i] = idle;
        }
    }
}
