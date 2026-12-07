using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    public static class HierarchyId
    {
        public static string Of(Transform root, Transform target)
        {
            if (!root || !target) return "";
            if (root == target) return "";
            var stack = new Stack<int>();
            var cur = target;
            while (cur && cur != root)
            {
                stack.Push(cur.GetSiblingIndex());
                cur = cur.parent;
            }
            if (cur != root) return "";
            var sb = new StringBuilder();
            while (stack.Count > 0)
            {
                if (sb.Length > 0) sb.Append('/');
                sb.Append(stack.Pop().ToString(CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static Transform Resolve(Transform root, string id)
        {
            if (!root) return null;
            if (string.IsNullOrEmpty(id)) return root;
            var cur = root;
            var parts = id.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
                    return null;
                if (index < 0 || index >= cur.childCount) return null;
                cur = cur.GetChild(index);
            }
            return cur;
        }

        public static string Label(Transform root, Transform target)
        {
            if (!root || !target) return "";
            if (root == target) return root.name;
            var stack = new Stack<string>();
            var cur = target;
            while (cur && cur != root)
            {
                stack.Push(cur.name);
                cur = cur.parent;
            }
            return cur == root ? string.Join("/", stack) : target.name;
        }
    }
}
