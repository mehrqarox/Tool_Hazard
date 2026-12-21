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
        /// sideways, turning an A-pose into a T-pose. The vertical direction
        /// (Y up or down) and the lateral axis are detected from the skeleton
        /// itself (classic RE models mirror in Z, Survivor NAB in X). Skeletons
        /// without a mirrored limb pair are returned unchanged.
        /// </summary>
        public static Matrix4x4[] LiftArmsToT(Matrix4x4[] world, IReadOnlyList<int> parents, bool straightenBody = false)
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

            // Parts outside the skeleton (for example unbound mesh slots in a
            // modded PLD) stay at the identity matrix. They are not part of the
            // rig and must not influence the pose statistics or look like a
            // central leaf (which would flip the inferred up direction).
            var active = new bool[count];
            int activeCount = 0;
            for (int i = 0; i < count; i++)
            {
                active[i] = parents[i] >= 0 || children[i].Count > 0;
                if (active[i]) activeCount++;
            }
            if (activeCount < 3) return world;

            float scale = 0;
            for (int i = 0; i < count; i++)
            {
                if (!active[i]) continue;
                for (int j = i + 1; j < count; j++)
                {
                    if (!active[j]) continue;
                    scale = Math.Max(scale, Vector3.Distance(positions[i], positions[j]));
                }
            }
            if (scale <= 0) return world;
            float tolerance = Math.Max(0.25f, scale * 0.08f);

            var depth = new int[count];
            for (int i = 0; i < count; i++)
            {
                int d = 0, current = parents[i];
                while (current >= 0 && current < count && current != i && d < count)
                {
                    d++;
                    current = parents[current];
                }
                depth[i] = d;
            }

            // Choose the mirror pair that is most likely the arms. Height
            // direction is inferred from the skeleton itself: find the leaf
            // closest to the body's central lateral plane (the head) and treat
            // the side it extends from the rest of the skeleton as "up". Arms
            // attach higher on the torso than the legs. Ties fall back to the
            // parent nearer the root, then span and finally part index.
            if (straightenBody) StraightenBody();

            int left = -1, right = -1, lateralAxis = 0;
            float bestUpScore = float.MinValue;
            float bestParentDepth = float.MaxValue, bestSpan = -1, bestIndexRank = float.MinValue;
            var sortedY = Enumerable.Range(0, count).Where(i => active[i]).Select(i => positions[i].Y).OrderBy(y => y).ToArray();
            float medianY = sortedY[sortedY.Length / 2];
            for (int axis = 0; axis < 2; axis++)
            {
                var sortedLateral = Enumerable.Range(0, count).Where(i => active[i])
                    .Select(i => axis == 0 ? positions[i].X : positions[i].Z).OrderBy(v => v).ToArray();
                float medianLateral = sortedLateral[sortedLateral.Length / 2];
                float headY = medianY, bestCentral = float.MaxValue, bestExtreme = -1;
                for (int i = 0; i < count; i++)
                {
                    if (!active[i] || children[i].Count != 0) continue;
                    float lateral = (axis == 0 ? positions[i].X : positions[i].Z) - medianLateral;
                    float extreme = Math.Abs(positions[i].Y - medianY);
                    if (Math.Abs(lateral) < bestCentral - 1e-4f ||
                        (Math.Abs(Math.Abs(lateral) - bestCentral) <= 1e-4f && extreme > bestExtreme))
                    { bestCentral = Math.Abs(lateral); bestExtreme = extreme; headY = positions[i].Y; }
                }
                float upSign = headY < medianY ? -1f : 1f;
                for (int parent = 0; parent < count; parent++)
                {
                    List<int> siblings = children[parent];
                    for (int a = 0; a < siblings.Count; a++)
                    {
                        for (int b = a + 1; b < siblings.Count; b++)
                        {
                            int x = siblings[a], y = siblings[b];
                            Vector3 px = positions[x], py = positions[y], pp = positions[parent];
                            float lx = (axis == 0 ? px.X : px.Z) - (axis == 0 ? pp.X : pp.Z);
                            float ly = (axis == 0 ? py.X : py.Z) - (axis == 0 ? pp.X : pp.Z);
                            float ox = axis == 0 ? px.Z : px.X;
                            float oy = axis == 0 ? py.Z : py.X;
                            if (lx * ly >= 0) continue;
                            // Mirror symmetry must hold relative to the limb's
                            // own lateral offset. Comparing against the whole
                            // skeleton scale lets a central joint near the
                            // body axis (floating point noise) pair up with a
                            // real limb root.
                            float mirrorScale = Math.Max(Math.Abs(lx), Math.Abs(ly));
                            float mirrorMin = Math.Min(Math.Abs(lx), Math.Abs(ly));
                            if (mirrorScale < scale * 0.005f ||
                                mirrorMin < mirrorScale * 0.25f) continue;
                            float mirrorTolerance = Math.Max(0.25f, mirrorScale * 0.35f);
                            if (Math.Abs(lx + ly) > mirrorTolerance ||
                                Math.Abs(lx + ly) > tolerance ||
                                Math.Abs(px.Y - py.Y) > tolerance ||
                                Math.Abs(ox - oy) > tolerance) continue;
                            // Short two-joint limbs are common in Survivor NAB
                            // enemy skeletons, so a single descendant is enough
                            // to qualify a mirrored pair as limbs.
                            if (descendants[x] < 1 || descendants[y] < 1) continue;
                            float span = Math.Min(SubtreeSpan(x), SubtreeSpan(y));
                            float parentDepth = depth[parent];
                            float indexRank = -(x + y);
                            float upScore = upSign * ((px.Y + py.Y) * 0.5f - medianY);
                            bool better = upScore > bestUpScore + 1e-4f ||
                                (Math.Abs(upScore - bestUpScore) <= 1e-4f &&
                                 (parentDepth < bestParentDepth - 1e-4f ||
                                  (Math.Abs(parentDepth - bestParentDepth) <= 1e-4f &&
                                   (span > bestSpan + 1e-4f ||
                                    (Math.Abs(span - bestSpan) <= 1e-4f && indexRank > bestIndexRank)))));
                            if (better)
                            {
                                bestUpScore = upScore; bestParentDepth = parentDepth;
                                bestSpan = span; bestIndexRank = indexRank;
                                left = x; right = y; lateralAxis = axis;
                            }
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

                if (straightenBody)
                {
                    // Survivor NAB bones keep the mesh in bone space and run
                    // along local +Y (including bent wrists/hands in the bind
                    // pose). Align every node's local +Y, terminal included,
                    // to the lateral target so the rendered limbs are straight
                    // and lie flat in the T-pose.
                    Vector3 target = axis == 0 ? new Vector3(side, 0, 0) : new Vector3(0, 0, side);
                    foreach (int node in chain) AlignAxis(node, Vector3.UnitY, target);
                    return;
                }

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

            void StraightenBody()
            {
                // Survivor NAB bind poses are hunched/walking stances rather
                // than an A-pose. Before lifting the arms, orient the spine
                // chain upright and both leg chains straight down along the
                // inferred vertical axis.
                var activeSortedY = Enumerable.Range(0, count).Where(i => active[i])
                    .Select(i => positions[i].Y).OrderBy(y => y).ToArray();
                float verticalMedian = activeSortedY[activeSortedY.Length / 2];
                var activeSortedX = Enumerable.Range(0, count).Where(i => active[i])
                    .Select(i => positions[i].X).OrderBy(x => x).ToArray();
                float lateralMedian = activeSortedX[activeSortedX.Length / 2];
                int headLeaf = -1;
                float bestLateral = float.MaxValue, bestExtreme = -1;
                for (int i = 0; i < count; i++)
                {
                    if (!active[i] || children[i].Count != 0) continue;
                    float lateral = Math.Abs(positions[i].X - lateralMedian);
                    float extreme = Math.Abs(positions[i].Y - verticalMedian);
                    if (lateral < bestLateral - 1e-4f ||
                        (Math.Abs(lateral - bestLateral) <= 1e-4f && extreme > bestExtreme))
                    { bestLateral = lateral; bestExtreme = extreme; headLeaf = i; }
                }
                if (headLeaf < 0) return;
                float up = positions[headLeaf].Y < verticalMedian ? -1f : 1f;

                // The lowest mirrored sibling pair with descendants is the
                // legs; the highest is the arms handled below.
                int legLeft = -1, legRight = -1;
                float legScore = float.MaxValue, legSpan = -1;
                for (int parent = 0; parent < count; parent++)
                {
                    List<int> siblings = children[parent];
                    for (int a = 0; a < siblings.Count; a++)
                    {
                        for (int b = a + 1; b < siblings.Count; b++)
                        {
                            int x = siblings[a], y = siblings[b];
                            Vector3 px = positions[x], py = positions[y], pp = positions[parent];
                            float lx = px.X - pp.X, ly = py.X - pp.X;
                            if (lx * ly >= 0) continue;
                            float mirrorScale = Math.Max(Math.Abs(lx), Math.Abs(ly));
                            float mirrorMin = Math.Min(Math.Abs(lx), Math.Abs(ly));
                            if (mirrorScale < scale * 0.005f || mirrorMin < mirrorScale * 0.25f) continue;
                            float mirrorTolerance = Math.Max(0.25f, mirrorScale * 0.35f);
                            if (Math.Abs(lx + ly) > mirrorTolerance || Math.Abs(lx + ly) > tolerance ||
                                Math.Abs(px.Y - py.Y) > tolerance || Math.Abs(px.Z - py.Z) > tolerance) continue;
                            if (descendants[x] < 1 || descendants[y] < 1) continue;
                            float span = Math.Min(SubtreeSpan(x), SubtreeSpan(y));
                            float score = up * ((px.Y + py.Y) * 0.5f - verticalMedian);
                            if (score < legScore - 1e-4f ||
                                (Math.Abs(score - legScore) <= 1e-4f && span > legSpan + 1e-4f))
                            { legScore = score; legSpan = span; legLeft = x; legRight = y; }
                        }
                    }
                }

                // Torso/spine chain from the shared waist ancestor to the head.
                if (legLeft >= 0)
                {
                    var headAncestors = new HashSet<int>();
                    for (int n = headLeaf; n >= 0 && n < count; n = parents[n])
                    {
                        headAncestors.Add(n);
                        if (parents[n] == n) break;
                    }
                    int waist = -1;
                    for (int n = legLeft; n >= 0 && n < count; n = parents[n])
                    {
                        if (headAncestors.Contains(n)) { waist = n; break; }
                        if (parents[n] == n) break;
                    }
                    if (waist >= 0)
                    {
                        var spine = new List<int>();
                        for (int n = headLeaf; n >= 0 && n < count; n = parents[n])
                        {
                            spine.Add(n);
                            if (n == waist) break;
                        }
                        spine.Reverse();
                        Vector3 upAxis = new Vector3(0, up, 0);
                        foreach (int node in spine)
                            AlignAxis(node, new Vector3(0, -1, 0), upAxis);
                    }
                    Vector3 downAxis = new Vector3(0, -up, 0);
                    AlignLeg(legLeft, downAxis);
                    AlignLeg(legRight, downAxis);
                }

                void AlignLeg(int root, Vector3 downAxis)
                {
                    int node = root;
                    while (node >= 0 && node < count)
                    {
                        AlignAxis(node, new Vector3(0, 1, 0), downAxis);
                        int next = -1, best = -1;
                        foreach (int child in children[node])
                            if (descendants[child] > best) { best = descendants[child]; next = child; }
                        node = next;
                    }
                }

            }

            void AlignAxis(int node, Vector3 localAxis, Vector3 target)
            {
                Vector3 current = Vector3.TransformNormal(localAxis, world[node]);
                if (current.LengthSquared() < 1e-8f) return;
                current = Vector3.Normalize(current);
                float dot = Math.Clamp(Vector3.Dot(current, target), -1f, 1f);
                if (dot > 0.999999f) return;
                Vector3 axis = Vector3.Cross(current, target);
                Matrix4x4 rotation;
                if (axis.LengthSquared() < 1e-8f)
                {
                    // Opposite directions: pick any perpendicular axis.
                    Vector3 fallback = Math.Abs(target.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
                    axis = Vector3.Cross(current, fallback);
                    rotation = Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
                }
                else
                {
                    rotation = Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(dot));
                }
                Vector3 pivot = positions[node];
                Matrix4x4 aroundPivot = Matrix4x4.CreateTranslation(-pivot) * rotation * Matrix4x4.CreateTranslation(pivot);
                RotateSubtree(node, aroundPivot);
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
