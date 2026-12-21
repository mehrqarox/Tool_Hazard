using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Tool_Hazard.Biohazard.Model
{
    /// <summary>
    /// Computes per-part world transforms for an EMR skeleton.
    /// </summary>
    public static class EmrPose
    {
        /// <summary>
        /// Builds the world matrix of every skeleton part for one keyframe.
        /// With <paramref name="restPose"/> the keyframe rotations are ignored,
        /// giving the skeleton's rest (bind) pose. Use
        /// <see cref="BuildTPoseTransforms"/> for a real T-pose.
        /// </summary>
        public static Matrix4x4[] BuildPartTransforms(Emr? skeleton, int partCount, int keyFrameIndex, bool restPose = false)
        {
            var result = Enumerable.Repeat(Matrix4x4.Identity, partCount).ToArray();
            if (skeleton == null || skeleton.NumParts == 0) return result;

            Emr.KeyFrame[] keyFrames = skeleton.KeyFrames;
            bool hasPose = keyFrames.Length != 0 && !restPose;
            int poseIndex = Math.Clamp(keyFrameIndex, 0, Math.Max(0, keyFrames.Length - 1));
            var visited = new bool[Math.Min(partCount, skeleton.NumParts)];

            void Visit(int partIndex, Matrix4x4 parent)
            {
                if ((uint)partIndex >= (uint)visited.Length || visited[partIndex]) return;
                visited[partIndex] = true;

                Emr.Vector offset = partIndex == 0 && hasPose
                    ? keyFrames[poseIndex].Offset
                    : skeleton.GetRelativePosition(partIndex);
                Matrix4x4 local = Matrix4x4.Identity;
                if (hasPose)
                {
                    Emr.Vector angle = keyFrames[poseIndex].GetAngle(partIndex);
                    const float unit = MathF.PI * 2.0f / 4096.0f;
                    local = Matrix4x4.CreateRotationZ(angle.z * unit)
                        * Matrix4x4.CreateRotationY(angle.y * unit)
                        * Matrix4x4.CreateRotationX(angle.x * unit);
                }
                local *= Matrix4x4.CreateTranslation(offset.x, offset.y, offset.z);
                result[partIndex] = local * parent;

                foreach (byte child in skeleton.GetArmatureParts(partIndex))
                    Visit(child, result[partIndex]);
            }

            Visit(0, Matrix4x4.Identity);
            return result;
        }

        /// <summary>
        /// Builds a real T-pose for an EMR skeleton: the rest pose with the
        /// arm chains lifted to horizontal.
        /// </summary>
        public static Matrix4x4[] BuildTPoseTransforms(Emr? skeleton, int partCount)
        {
            Matrix4x4[] world = BuildPartTransforms(skeleton, partCount, 0, restPose: true);
            if (skeleton == null) return world;

            var parents = new int[world.Length];
            for (int i = 0; i < parents.Length; i++) parents[i] = -1;
            int parts = Math.Min(skeleton.NumParts, world.Length);
            for (int i = 0; i < parts; i++)
            {
                foreach (byte child in skeleton.GetArmatureParts(i))
                {
                    if (child < parents.Length) parents[child] = i;
                }
            }
            return LiftArmsToT(world, parents);
        }

        /// <summary>
        /// Lifts the arms of a world-space skeleton so both limb chains point
        /// sideways, turning an A-pose into a T-pose. Y is assumed vertical;
        /// the lateral axis is detected from the mirrored limb pair (classic
        /// RE models mirror in Z, others in X). Skeletons without a mirrored
        /// limb pair are returned unchanged.
        /// </summary>
        public static Matrix4x4[] LiftArmsToT(Matrix4x4[] world, IReadOnlyList<int> parents)
        {
            int count = Math.Min(world.Length, parents.Count);
            if (count < 3) return world;

            var positions = new Vector3[world.Length];
            for (int i = 0; i < world.Length; i++) positions[i] = world[i].Translation;

            var children = new List<int>[count];
            for (int i = 0; i < count; i++) children[i] = new List<int>();
            for (int i = 0; i < count; i++)
            {
                int parent = parents[i];
                if (parent >= 0 && parent < count && parent != i) children[parent].Add(i);
            }

            var descendants = new int[count];
            int CountDescendants(int node)
            {
                int total = 0;
                foreach (int child in children[node]) total += 1 + CountDescendants(child);
                return descendants[node] = total;
            }
            for (int i = 0; i < count; i++)
            {
                if (parents[i] < 0 || parents[i] >= count) CountDescendants(i);
            }

            float scale = 0;
            for (int i = 0; i < count; i++)
            {
                for (int j = i + 1; j < count; j++)
                    scale = Math.Max(scale, Vector3.Distance(positions[i], positions[j]));
            }
            if (scale <= 0) return world;
            float tolerance = Math.Max(0.25f, scale * 0.08f);

            // Choose the mirror pair that is most likely the arms. Span alone
            // picked the legs on some models (a splits pose) and height fails
            // because Y may point up or down depending on the game. Part lists
            // conventionally number the torso and arms before the legs, so the
            // pair with the lowest indices wins, with span as the tie-break.
            // The mirror axis is the lateral axis.
            int left = -1, right = -1, lateralAxis = 0;
            float bestRank = float.MinValue, bestSpan = -1;
            for (int axis = 0; axis < 2; axis++)
            {
                for (int parent = 0; parent < count; parent++)
                {
                    List<int> siblings = children[parent];
                    for (int a = 0; a < siblings.Count; a++)
                    {
                        for (int b = a + 1; b < siblings.Count; b++)
                        {
                            int x = siblings[a], y = siblings[b];
                            Vector3 px = positions[x], py = positions[y];
                            float lx = axis == 0 ? px.X : px.Z;
                            float ly = axis == 0 ? py.X : py.Z;
                            float ox = axis == 0 ? px.Z : px.X;
                            float oy = axis == 0 ? py.Z : py.X;
                            if (lx * ly >= 0) continue;
                            if (Math.Abs(lx + ly) > tolerance ||
                                Math.Abs(px.Y - py.Y) > tolerance ||
                                Math.Abs(ox - oy) > tolerance) continue;
                            if (descendants[x] < 2 || descendants[y] < 2) continue;
                            float span = Math.Min(SubtreeSpan(x), SubtreeSpan(y));
                            float rank = -(x + y);
                            if (rank > bestRank + 1e-4f ||
                                (Math.Abs(rank - bestRank) <= 1e-4f && span > bestSpan))
                            { bestRank = rank; bestSpan = span; left = x; right = y; lateralAxis = axis; }
                        }
                    }
                }
            }
            if (left < 0) return world;

            LiftLimb(left, lateralAxis);
            LiftLimb(right, lateralAxis);
            return world;

            float SubtreeSpan(int node)
            {
                float span = 0;
                var stack = new Stack<int>();
                stack.Push(node);
                while (stack.Count > 0)
                {
                    int current = stack.Pop();
                    span = Math.Max(span, Vector3.Distance(positions[current], positions[node]));
                    foreach (int child in children[current]) stack.Push(child);
                }
                return span;
            }

            void LiftLimb(int limbRoot, int axis)
            {
                float side = MathF.Sign(axis == 0 ? positions[limbRoot].X : positions[limbRoot].Z);
                if (side == 0) side = 1;

                var chain = new List<int> { limbRoot };
                int current = limbRoot;
                while (children[current].Count > 0)
                {
                    int next = -1, bestDesc = -1;
                    foreach (int child in children[current])
                    {
                        if (descendants[child] > bestDesc) { bestDesc = descendants[child]; next = child; }
                    }
                    if (next < 0) break;
                    chain.Add(next);
                    current = next;
                }
                if (chain.Count < 2) return;

                // Rotate every chain joint so each limb segment lies flat.
                for (int i = 0; i < chain.Count - 1; i++)
                {
                    int joint = chain[i];
                    Vector3 pivot = positions[joint];
                    Vector3 direction = positions[chain[i + 1]] - pivot;
                    if (direction.LengthSquared() < 1e-8f) continue;
                    float angle = ChooseFlatAngle(direction, axis, side);
                    if (Math.Abs(angle) < 1e-5f) continue;

                    Matrix4x4 rotation = Matrix4x4.CreateTranslation(-pivot)
                        * (axis == 0 ? Matrix4x4.CreateRotationZ(angle) : Matrix4x4.CreateRotationX(angle))
                        * Matrix4x4.CreateTranslation(pivot);
                    RotateSubtree(joint, rotation);
                }
            }

            void RotateSubtree(int node, Matrix4x4 rotation)
            {
                world[node] *= rotation;
                positions[node] = world[node].Translation;
                foreach (int child in children[node]) RotateSubtree(child, rotation);
            }
        }

        // Angle that makes a limb segment point sideways (flat) on the given side.
        private static float ChooseFlatAngle(Vector3 direction, int lateralAxis, float side)
        {
            float reference = lateralAxis == 0
                ? MathF.Atan2(direction.Y, direction.X)
                : MathF.Atan2(direction.Y, direction.Z);
            float target = side > 0 ? 0 : MathF.PI;
            float baseAngle = target - reference;

            float best = baseAngle, bestScore = float.MinValue;
            foreach (float candidate in new[] { baseAngle, -baseAngle, baseAngle + MathF.PI, -baseAngle + MathF.PI })
            {
                Matrix4x4 rotation = lateralAxis == 0
                    ? Matrix4x4.CreateRotationZ(candidate)
                    : Matrix4x4.CreateRotationX(candidate);
                Vector3 rotated = Vector3.Transform(direction, rotation);
                float lateral = lateralAxis == 0 ? rotated.X : rotated.Z;
                float score = -Math.Abs(rotated.Y) * 10 + lateral * side;
                if (score > bestScore) { bestScore = score; best = candidate; }
            }
            return best;
        }
    }
}
