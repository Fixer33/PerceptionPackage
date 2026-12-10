using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Fixer33.Perception.Editor
{
    /// <summary>Collects coloured quads into meshes (32-bit indices, split every million vertices).</summary>
    internal sealed class QuadMeshBuilder
    {
        private const int MaxVertices = 1_000_000;

        private readonly List<Vector3> _vertices = new();
        private readonly List<Color32> _colors = new();
        private readonly List<int> _indices = new();
        private readonly List<Mesh> _meshes = new();

        public int Quads { get; private set; }

        public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color32 color)
        {
            if (_vertices.Count + 4 > MaxVertices)
                Flush();

            int i = _vertices.Count;
            _vertices.Add(a);
            _vertices.Add(b);
            _vertices.Add(c);
            _vertices.Add(d);
            _colors.Add(color);
            _colors.Add(color);
            _colors.Add(color);
            _colors.Add(color);
            _indices.Add(i);
            _indices.Add(i + 1);
            _indices.Add(i + 2);
            _indices.Add(i);
            _indices.Add(i + 2);
            _indices.Add(i + 3);
            Quads++;
        }

        /// <summary>Quad on the face of an axis-aligned box: <paramref name="axis"/> 0-2, <paramref name="positive"/> side.</summary>
        public void BoxFace(Vector3 min, Vector3 size, int axis, bool positive, Color32 color)
        {
            int u = (axis + 1) % 3;
            int v = (axis + 2) % 3;
            Vector3 origin = min;
            if (positive)
                origin[axis] += size[axis];
            Vector3 du = Vector3.zero;
            du[u] = size[u];
            Vector3 dv = Vector3.zero;
            dv[v] = size[v];
            Quad(origin, origin + du, origin + du + dv, origin + dv, color);
        }

        public void Cube(Vector3 center, float size, Color32 color)
        {
            Vector3 min = center - Vector3.one * (size * 0.5f);
            for (int axis = 0; axis < 3; axis++)
            {
                BoxFace(min, Vector3.one * size, axis, true, Shade(color, axis, true));
                BoxFace(min, Vector3.one * size, axis, false, Shade(color, axis, false));
            }
        }

        /// <summary>Simple fixed lighting by face direction so shapes read without a light.</summary>
        public static Color32 Shade(Color32 color, int axis, bool positive)
        {
            float k = axis == 1 ? (positive ? 1f : 0.45f) : axis == 0 ? (positive ? 0.8f : 0.7f) : (positive ? 0.62f : 0.9f);
            return new Color32((byte)(color.r * k), (byte)(color.g * k), (byte)(color.b * k), color.a);
        }

        /// <summary>Ends the build: the meshes made since the last call (the builder can be reused).</summary>
        public List<Mesh> Finish()
        {
            Flush();
            var result = new List<Mesh>(_meshes);
            _meshes.Clear();
            Quads = 0;
            return result;
        }

        private void Flush()
        {
            if (_vertices.Count == 0)
                return;

            var mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, indexFormat = IndexFormat.UInt32 };
            mesh.SetVertices(_vertices);
            mesh.SetColors(_colors);
            mesh.SetIndices(_indices, MeshTopology.Triangles, 0, false);
            mesh.RecalculateBounds();
            _meshes.Add(mesh);
            _vertices.Clear();
            _colors.Clear();
            _indices.Clear();
        }

        public static void Destroy(List<Mesh> meshes)
        {
            if (meshes == null)
                return;
            foreach (Mesh mesh in meshes)
            {
                if (mesh != null)
                    Object.DestroyImmediate(mesh);
            }

            meshes.Clear();
        }
    }
}
