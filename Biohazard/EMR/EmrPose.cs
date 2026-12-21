using System;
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
        /// giving the skeleton's rest (bind) pose, which is the T-pose the
        /// classic RE1/RE2/RE3/Survivor models were authored in.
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
    }
}
