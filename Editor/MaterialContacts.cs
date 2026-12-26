using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Lets the skinned mesh merger merge renderers that VRChat's material-contact receivers (contact components that drive material properties) name.
    // A renderer's contact set is the logical contacts aimed at it; two renderers merge only when their sets match.
    // - Receivers on one object with identical serialized data are one logical contact covering the union of their target lists (as VRChat's own
    //   contact chunking across several components implies).
    // - A merge rewrites every aimed receiver's list onto the host and dedupes it.
    // - The SDK ships as assemblies: beyond the two property names below no behaviour is hard-coded. A receiver's whole serialized data (minus
    //   targets and self/prefab plumbing) is its fingerprint.
    // - Fails closed: a receiver that cannot be read, or in Exclude Objects (its references must not be rewritten), keeps its renderers apart.
    internal sealed class MaterialContacts
    {
        internal const string ReceiverTypeName = "VRCContactReceiver";
        // If the SDK renames either, every receiver reads as unreadable and its renderers do not merge.
        private const string WriteFlag = "writeToMaterials";
        private const string TargetArray = "shaderTargetRenderers";
        private const int Driven = 4; // VRChat drives the first four renderers of the list.

        private sealed class Receiver
        {
            internal Component ReceiverComponent;
            internal bool Readable;     // both structural properties found, whole serialized data read
            internal bool IsMaterial;   // writeToMaterials; otherwise the renderer reference cannot drive anything
            internal int Targets;       // entries in its list
            internal string Identity = ""; // logical contact, unique per receiver when not usable
        }

        private readonly Dictionary<Component, Receiver> receivers = new Dictionary<Component, Receiver>();
        private readonly Dictionary<Renderer, string> keys = new Dictionary<Renderer, string>();
        private readonly Dictionary<Renderer, List<Receiver>> aimedAt = new Dictionary<Renderer, List<Receiver>>();

        internal static MaterialContacts Build(GameObject root)
        {
            var contacts = new MaterialContacts();
            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (!component || component.GetType().Name != ReceiverTypeName) continue;
                var receiver = new Receiver { ReceiverComponent = component };
                using (var serialized = new SerializedObject(component))
                {
                    var flag = serialized.FindProperty(WriteFlag);
                    var array = serialized.FindProperty(TargetArray);
                    receiver.Readable = flag != null && flag.propertyType == SerializedPropertyType.Boolean && array != null && array.isArray;
                    if (receiver.Readable)
                    {
                        receiver.IsMaterial = flag.boolValue;
                        string fingerprint = Fingerprint(serialized, component);
                        receiver.Readable = fingerprint != null;
                        if (receiver.Readable && receiver.IsMaterial)
                        {
                            bool excluded = Exclusions.Excluded(component);
                            // Equal data on one object means one contact; excluded receivers must not have their
                            // references rewritten, so each poisons its renderers with a per-receiver identity.
                            receiver.Identity = !excluded
                                ? component.gameObject.GetInstanceID() + "#" + fingerprint
                                : "excluded:" + component.GetInstanceID();
                        }
                    }
                }
                contacts.receivers[component] = receiver;
                if (!receiver.Readable || !receiver.IsMaterial) continue;
                using (var serialized = new SerializedObject(component))
                {
                    var array = serialized.FindProperty(TargetArray);
                    receiver.Targets = array.arraySize;
                    for (int i = 0; i < array.arraySize; i++)
                    {
                        // Null entries (a deleted target) drop out, as VRChat itself ignores them.
                        if (!(array.GetArrayElementAtIndex(i).objectReferenceValue is Renderer renderer)) continue;
                        contacts.aimedAt.At(renderer).Add(receiver);
                    }
                }
            }
            foreach (var pair in contacts.aimedAt)
            {
                var sb = new StringBuilder();
                foreach (var identity in pair.Value.Select(r => r.Identity).Distinct().OrderBy(s => s, StringComparer.Ordinal))
                    sb.Append(sb.Length == 0 ? identity : ";" + identity);
                contacts.keys[pair.Key] = sb.ToString();
            }
            return contacts;
        }

        internal string KeyFor(Renderer renderer) => renderer && keys.TryGetValue(renderer, out var key) ? key : "";

        internal const string Other = "another component refers to it";

        // Null when the reference is allowed through.
        internal string Blocking(Component component)
        {
            if (!receivers.TryGetValue(component, out var receiver)) return Other;
            if (!receiver.Readable) return "could not read its material contact components";
            if (!receiver.IsMaterial) return null; // Inert: names the renderer but nothing can drive it.
            if (Exclusions.Excluded(receiver.ReceiverComponent)) return "its material contact sits in the Exclude Objects list";
            // A merge shortens the list: a renderer that was never driven would move up into the driven ones.
            if (receiver.Targets > Driven) return "its material contact lists more than " + Driven + " renderers, of which VRChat drives the first " + Driven;
            return null;
        }

        // After a merge: members become the host in every aimed receiver's target list; the host keeps its slot, duplicates go. Only arrays this
        // model read are touched; a list only shrinks, so the SDK's per-receiver renderer cap is never exceeded. Returns the count of receivers
        // rewritten.
        internal int Retarget(IReadOnlyList<SkinnedMeshRenderer> members, SkinnedMeshRenderer host, Journal journal)
        {
            var touched = members.Where(m => m).Distinct()
                .SelectMany(m => aimedAt.TryGetValue(m, out var list) ? list : Enumerable.Empty<Receiver>())
                .Select(r => r.ReceiverComponent).Distinct().ToList();
            int repacked = 0;
            foreach (var component in touched)
                using (var serialized = new SerializedObject(component))
                {
                    var array = serialized.FindProperty(TargetArray);
                    if (array == null) continue;
                    var original = Enumerable.Range(0, array.arraySize).Select(i => array.GetArrayElementAtIndex(i).objectReferenceValue).ToList();
                    var kept = new List<Object>();
                    var seen = new HashSet<Object>();
                    foreach (var value in original)
                    {
                        if (!value) { kept.Add(null); continue; }
                        var mapped = members.Any(m => m == value) ? (Object)host : value;
                        if (mapped && !seen.Add(mapped)) continue; // The member slot joined the host's.
                        kept.Add(mapped);
                    }
                    if (kept.Count == original.Count && kept.Zip(original, (a, b) => a == b).All(same => same)) continue;
                    for (int i = original.Count - 1; i >= kept.Count; i--) array.DeleteArrayElementAtIndex(i);
                    for (int i = 0; i < kept.Count; i++) array.GetArrayElementAtIndex(i).objectReferenceValue = kept[i];
                    journal.Do(() => serialized.ApplyModifiedPropertiesWithoutUndo(), Edit.AsNow(component));
                    repacked++;
                }
            return repacked;
        }

        // Every serialized value in Unity's order; null when a property is of a kind this cannot read. Skips what does not decide contact behaviour:
        // renderer targets (in the contact set), own object links, cosmetic Unity fields, prefab plumbing.
        private static string Fingerprint(SerializedObject serialized, Component owner)
        {
            var sb = new StringBuilder();
            var it = serialized.GetIterator();
            bool enter = true;
            while (it.Next(enter))
            {
                string path = it.propertyPath;
                int dot = path.IndexOf('.');
                string head = dot < 0 ? path : path.Substring(0, dot);
                if (head == "m_GameObject" || head == "m_ObjectHideFlags" || head == "m_EditorHideFlags" || head == "m_Name" ||
                    head == "m_EditorClassIdentifier" || head == TargetArray || head.StartsWith("m_CorrespondingSourceObject", StringComparison.Ordinal) ||
                    head.StartsWith("m_Prefab", StringComparison.Ordinal)) { enter = false; continue; }
                enter = true;
                switch (it.propertyType)
                {
                    case SerializedPropertyType.Generic:
                    case SerializedPropertyType.ArraySize: break; // Headers; their values follow as children.
                    case SerializedPropertyType.Integer: Append(sb, path, "i" + it.longValue); break;
                    case SerializedPropertyType.Boolean: Append(sb, path, it.boolValue ? "1" : "0"); break;
                    case SerializedPropertyType.Float: Append(sb, path, "f" + it.doubleValue.ToString("R")); break;
                    case SerializedPropertyType.String: Append(sb, path, "s" + it.stringValue.Length + ":" + it.stringValue); break;
                    case SerializedPropertyType.Enum:
                        Append(sb, path, "e" + (it.enumValueIndex >= 0 && it.enumNames != null && it.enumValueIndex < it.enumNames.Length
                            ? it.enumNames[it.enumValueIndex] : "#" + it.enumValueIndex));
                        break;
                    case SerializedPropertyType.LayerMask: Append(sb, path, "m" + it.intValue); break;
                    case SerializedPropertyType.ObjectReference:
                        var value = it.objectReferenceValue;
                        if (value == owner || value is GameObject gameObject && gameObject == owner.gameObject) break;
                        Append(sb, path, "r" + (value ? value.GetType().Name + "#" + value.GetInstanceID() : "0"));
                        break;
                    case SerializedPropertyType.Vector2: Append(sb, path, "v" + V(it.vector2Value.x, it.vector2Value.y)); break;
                    case SerializedPropertyType.Vector3: Append(sb, path, "v" + V(it.vector3Value.x, it.vector3Value.y, it.vector3Value.z)); break;
                    case SerializedPropertyType.Vector4: Append(sb, path, "v" + V(it.vector4Value.x, it.vector4Value.y, it.vector4Value.z, it.vector4Value.w)); break;
                    case SerializedPropertyType.Quaternion: var q = it.quaternionValue; Append(sb, path, "v" + V(q.x, q.y, q.z, q.w)); break;
                    case SerializedPropertyType.Vector2Int: Append(sb, path, "v" + it.vector2IntValue.x + "," + it.vector2IntValue.y); break;
                    case SerializedPropertyType.Vector3Int: Append(sb, path, "v" + it.vector3IntValue.x + "," + it.vector3IntValue.y + "," + it.vector3IntValue.z); break;
                    case SerializedPropertyType.Rect: Append(sb, path, "q" + V(it.rectValue.x, it.rectValue.y, it.rectValue.width, it.rectValue.height)); break;
                    case SerializedPropertyType.RectInt: Append(sb, path, "q" + it.rectIntValue.x + "," + it.rectIntValue.y + "," + it.rectIntValue.width + "," + it.rectIntValue.height); break;
                    case SerializedPropertyType.Bounds:
                        Append(sb, path, "b" + V(it.boundsValue.center.x, it.boundsValue.center.y, it.boundsValue.center.z) +
                            "/" + V(it.boundsValue.extents.x, it.boundsValue.extents.y, it.boundsValue.extents.z));
                        break;
                    case SerializedPropertyType.BoundsInt:
                        Append(sb, path, "b" + it.boundsIntValue.center.x + "," + it.boundsIntValue.center.y + "," + it.boundsIntValue.center.z +
                            "/" + it.boundsIntValue.size.x + "," + it.boundsIntValue.size.y + "," + it.boundsIntValue.size.z);
                        break;
                    case SerializedPropertyType.Color: Append(sb, path, "c" + V(it.colorValue.r, it.colorValue.g, it.colorValue.b, it.colorValue.a)); break;
                    default: return null; // A kind this cannot read: fail closed, renderers stay apart.
                }
            }
            return sb.ToString();
        }

        private static void Append(StringBuilder sb, string path, string token) => sb.Append(path).Append('=').Append(token).Append(';');
        private static string V(params float[] values) => string.Join(",", values.Select(v => v.ToString("R")));
    }
}
