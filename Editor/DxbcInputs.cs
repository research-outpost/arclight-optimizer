using System;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Input signature (ISGN/ISG1 chunk) of a compiled Direct3D stage, including system values such as SV_VertexID that Unity's attribute list leaves
    // out.
    internal static class DxbcInputs
    {
        internal static bool Has(byte[] bytes, string semantic)
        {
            if (bytes == null) return true; // Unreadable: assume it does.
            for (int start = 0; start + 32 < bytes.Length; start++)
            {
                if (bytes[start] != (byte)'D' || bytes[start + 1] != (byte)'X' || bytes[start + 2] != (byte)'B' || bytes[start + 3] != (byte)'C') continue;
                int chunks = BitConverter.ToInt32(bytes, start + 28);
                if (chunks < 0 || start + 32 + 4 * chunks > bytes.Length) return true; // Malformed: assume it does.
                for (int c = 0; c < chunks; c++)
                {
                    int offset = start + BitConverter.ToInt32(bytes, start + 32 + 4 * c);
                    if (offset < start || offset + 12 > bytes.Length) return true; // Malformed: assume it does.
                    string code = Encoding.ASCII.GetString(bytes, offset, 4);
                    if (code != "ISGN" && code != "ISG1") continue;
                    int data = offset + 8, count = BitConverter.ToInt32(bytes, data);
                    int size = code == "ISGN" ? 24 : 32, skip = code == "ISGN" ? 0 : 4;
                    if (count < 0 || data + 8 + (long)count * size > bytes.Length) return true; // Malformed: assume it does.
                    for (int e = 0; e < count; e++)
                    {
                        int name = data + BitConverter.ToInt32(bytes, data + 8 + e * size + skip);
                        if (name < 0 || name >= bytes.Length) return true; // Malformed: assume it does.
                        var text = new StringBuilder();
                        while (name < bytes.Length && bytes[name] != 0) text.Append((char)bytes[name++]);
                        if (string.Equals(text.ToString(), semantic, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    return false;
                }
                return true; // No input signature: assume it does.
            }
            return true;
        }
    }

    internal static class CompiledShader
    {
        // Whether any stage of an asked pass reads one of the inputs, or a pass is refused. Also true when a variant does not compile; clean is then
        // false: maybe a one-off compiler failure, so don't keep the answer on disk.
        internal static bool Reads(Material material, ShaderType[] stages, Func<ShaderData.Pass, bool> asked, Func<ShaderData.Pass, bool> refused, out bool clean, params string[] inputs)
        {
            clean = true;
            var cleanShaders = VertexStreamStripper.WithoutError(material.shader);
            try
            {
                var sub = ShaderUtil.GetShaderData(material.shader).ActiveSubshader;
                // Every variant a world's or the lighting's global keywords can pick, not only the material's own.
                var sets = VertexStreamStripper.VariantSets(material.shader, ref clean);
                foreach (var pass in Enumerable.Range(0, sub.PassCount).Select(sub.GetPass).Where(asked))
                {
                    if (refused(pass)) return true;
                    foreach (var stage in stages.Where(pass.HasShaderStage))
                        foreach (var extra in sets)
                        {
                            var info = pass.CompileVariant(stage, material.shaderKeywords.Concat(extra).ToArray(), ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                            if (!info.Success) clean = false;
                            if (!info.Success || inputs.Any(input => DxbcInputs.Has(info.ShaderData, input))) return true;
                        }
                }
                return false;
            }
            catch (Exception) { clean = false; return true; }
            finally { VertexStreamStripper.ClearErrors(cleanShaders); }
        }
    }
}
