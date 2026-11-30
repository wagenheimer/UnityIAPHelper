using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using UnityEditor;

using UnityEngine;

namespace Wagenheimer.IAPHelper.Editor
{
    /// <summary>
    /// Finds Inspector-wired UnityEvent calls (Button OnClick, IAPProductButton / IAPRestoreButton / form events,
    /// IAPHelper product events) that point at a method or object that no longer exists. Unity skips those calls
    /// at runtime without an error, so a purchase UI migrated from code to the Inspector can look wired and
    /// silently do nothing: the typical leftover of moving a form's purchase/restore methods into IAP Helper.
    /// Only the prefabs and open scenes that hold IAP Helper components are scanned.
    /// </summary>
    internal static class IAPEventWiringCheck
    {
        private const string Category = "Inspector Event Wiring";
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal static void Audit(List<AuditResult> results, IEnumerable<Component> iapComponents)
        {
            var roots = iapComponents
                .Where(c => c != null)
                .Select(c => c.transform.root.gameObject)
                .Distinct()
                .ToList();

            if (roots.Count == 0)
                return;

            var broken = new List<string>();
            int callCount = 0;
            foreach (var root in roots)
                ScanRoot(root, broken, ref callCount);

            results.Add(broken.Count == 0
                ? new AuditResult
                {
                    Category = Category,
                    Title = $"All {callCount} Inspector event call(s) on the IAP UI resolve",
                    Severity = AuditSeverity.Pass,
                    Detail = $"Checked {roots.Count} prefab/scene root(s) holding IAP Helper components."
                }
                : new AuditResult
                {
                    Category = Category,
                    Title = $"{broken.Count} Inspector event call(s) point at a missing method or object",
                    Severity = AuditSeverity.Fail,
                    Detail = "Unity skips these at runtime without an error, so the button or event does nothing:\n" +
                             string.Join("\n", broken.Select(b => "  " + b)),
                    FixHint = "Open each object and re-pick the method in the event list (or remove the entry). Purchases, prices " +
                              "and restore belong to IAPProductButton / IAPRestoreButton, which need no OnClick entry."
                });
        }

        private static void ScanRoot(GameObject root, List<string> broken, ref int callCount)
        {
            var location = DescribeRoot(root);
            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (component == null)
                    continue;

                var serialized = new SerializedObject(component);
                var property = serialized.GetIterator();
                while (property.Next(true))
                {
                    if (property.name != "m_Calls" || !property.isArray || property.propertyPath.IndexOf("m_PersistentCalls", StringComparison.Ordinal) < 0)
                        continue;

                    for (int i = 0; i < property.arraySize; i++)
                    {
                        callCount++;
                        var problem = Check(property.GetArrayElementAtIndex(i));
                        if (problem != null)
                            broken.Add($"{location} > {PathOf(component.transform)} > {component.GetType().Name}.{EventName(property)}: {problem}");
                    }
                }
            }
        }

        // Returns why the call cannot run, or null when it resolves.
        private static string Check(SerializedProperty call)
        {
            var target = call.FindPropertyRelative("m_Target");
            var method = call.FindPropertyRelative("m_MethodName")?.stringValue;
            var typeName = call.FindPropertyRelative("m_TargetAssemblyTypeName")?.stringValue;

            if (target == null || target.objectReferenceValue == null)
            {
                // An empty row the designer never filled in is harmless; one that names a method lost its target.
                return !string.IsNullOrEmpty(method)
                    ? $"target object is missing (was {ShortType(typeName)}.{method})"
                    : null;
            }

            if (string.IsNullOrEmpty(method))
                return "no method selected";

            var type = target.objectReferenceValue.GetType();
            return HasMethod(type, method) ? null : $"{type.Name}.{method} no longer exists";
        }

        private static bool HasMethod(Type type, string name)
        {
            for (var t = type; t != null; t = t.BaseType)
                if (t.GetMethods(AnyInstance | BindingFlags.Static | BindingFlags.DeclaredOnly).Any(m => m.Name == name))
                    return true;

            return false;
        }

        private static string EventName(SerializedProperty calls)
        {
            // "m_OnClick.m_PersistentCalls.m_Calls" -> "m_OnClick"; product events keep their array index.
            var path = calls.propertyPath;
            int cut = path.IndexOf(".m_PersistentCalls", StringComparison.Ordinal);
            return cut > 0 ? path.Substring(0, cut) : path;
        }

        private static string ShortType(string assemblyTypeName) =>
            string.IsNullOrEmpty(assemblyTypeName) ? "?" : assemblyTypeName.Split(',')[0];

        private static string DescribeRoot(GameObject root)
        {
            var path = AssetDatabase.GetAssetPath(root);
            return string.IsNullOrEmpty(path) ? $"Scene: {root.scene.path}" : $"Prefab: {path}";
        }

        private static string PathOf(Transform transform)
        {
            var path = transform.name;
            while (transform.parent != null)
            {
                transform = transform.parent;
                path = transform.name + "/" + path;
            }

            return path;
        }
    }
}
