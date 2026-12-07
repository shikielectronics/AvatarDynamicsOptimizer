using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    /// <summary>
    /// Constraintの「驱动される先(destination)」を解決し、親との相対姿勢が外部Sourceによって
    /// 動き得るTransformを集める。BoneMergeOptimizerの静的Pose検査はConstraintの再評価を
    /// 再現できないため、ここで求めた集合は統合禁止の保護に使う(BM4d)。
    ///
    /// Unity Constraintは配置Transform自身を驱动する。VRC SDK 3.7以降の
    /// VRC.SDK3.Dynamics.Constraint.Components.* は TargetTransform で配置先と別のTransformを
    /// 驱动できるため、配置先だけでなく実効destinationを見る必要がある。SDKへのコンパイル時
    /// 依存は作らず、ConstraintFollowerAdapterと同じ公開API(TargetTransform/Sources/
    /// SourceTransform)をreflectionで読む。
    /// </summary>
    internal static class BoneMergeConstraintMotion
    {
        private const BindingFlags MemberFlags =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>
        /// 1つ以上のSourceを持つConstraintのdestination集合。
        /// 親subtree内の兄弟Sourceも相対姿勢を変え得るため、Source位置による除外はしない。
        /// liveness(配置先のactive/enabled)では絞らない。無効化されたConstraintでも
        /// 衣装トグル等で有効化されれば驱动され、SDKのエディタ実行機構が姿勢を更新し得るため。
        /// </summary>
        internal static HashSet<Transform> CollectDrivenDestinations(GameObject avatar, Component[] components)
        {
            var result = new HashSet<Transform>();
            if (!avatar || components == null) return result;
            var root = avatar.transform;
            foreach (var component in components)
            {
                if (!component || component is Transform) continue;
                if (!IsConstraintComponent(component)) continue;
                var destination = ResolveDestination(component);
                if (!destination || !(destination == root || destination.IsChildOf(root))) continue;
                var sources = ResolveSources(component);
                // Constraintは親subtree内の兄弟TransformをSourceにしていても、相対姿勢を
                // 動かせる。Sourceの位置だけで安全とは判定せず、Sourceが1つでもあれば駆動先として扱う。
                if (sources.Any(source => source))
                    result.Add(destination);
            }
            return result;
        }

        /// <summary>boneからtargetまでの経路にConstraintの駆動destinationが含まれるか。</summary>
        internal static bool CrossesDrivenDestination(Transform bone, Transform target, HashSet<Transform> driven)
        {
            if (!bone || driven == null || driven.Count == 0) return false;
            for (var current = bone; current; current = current.parent)
            {
                if (driven.Contains(current)) return true;
                if (current == target) return false;
            }
            return false;
        }

        /// <summary>Constraintのdestination自身と、その子孫が駆動subtreeに含まれるか。</summary>
        internal static bool IsDrivenOrDescendant(Transform bone, HashSet<Transform> driven)
        {
            if (!bone || driven == null || driven.Count == 0) return false;
            for (var current = bone; current; current = current.parent)
                if (driven.Contains(current)) return true;
            return false;
        }

        private static bool IsConstraintComponent(Component component)
        {
            string fullName = component.GetType().FullName ?? component.GetType().Name;
            // 使用グラフ本体と同じ広めの判定(テスト用probe等も対象にする)。
            return fullName.IndexOf("Constraint", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static Transform ResolveDestination(Component component)
        {
            // VRC ConstraintはTargetTransformで別Transformを驱动できる。未設定なら配置先。
            var target = ReadTransformMember(component, "TargetTransform");
            return target ? target : component.transform;
        }

        private static List<Transform> ResolveSources(Component component)
        {
            var result = new List<Transform>();
            // Unity ConstraintはIConstraintを明示的実装するため、GetSource/sourceCountは
            // 名前ベースのreflectionでは見つからない。interface経由で直接読む。
            if (component is UnityEngine.Animations.IConstraint unityConstraint)
            {
                try
                {
                    for (int i = 0; i < unityConstraint.sourceCount; i++)
                    {
                        var source = unityConstraint.GetSource(i).sourceTransform;
                        if (source && !result.Contains(source)) result.Add(source);
                    }
                }
                catch { /* 診断補助なので読み取り差異では失敗させない */ }
                return result;
            }
            object sources = ReadMember(component, "Sources");
            if (sources is IEnumerable enumerable)
            {
                foreach (var item in enumerable) AddSource(result, item);
            }
            else if (sources != null)
            {
                // VRCConstraintSourceKeyableListはCountとindexerを公開APIとして持つ。
                try
                {
                    var countObj = ReadMember(sources, "Count");
                    int count = countObj == null ? 0 : Convert.ToInt32(countObj);
                    var itemProperty = FindIndexer(sources.GetType());
                    for (int i = 0; i < count && itemProperty != null; i++)
                        AddSource(result, itemProperty.GetValue(sources, new object[] { i }));
                }
                catch { /* SDK差異は下のGetSourceフォールバックで吸収 */ }
            }

            // Unity IConstraintはSourcesプロパティを出さずGetSourceCount/GetSourceを使う。
            if (result.Count == 0)
            {
                try
                {
                    var type = component.GetType();
                    var countMethod = type.GetMethod("GetSourceCount", MemberFlags);
                    var getMethod = type.GetMethod("GetSource", MemberFlags);
                    if (countMethod != null && getMethod != null)
                    {
                        int count = Convert.ToInt32(countMethod.Invoke(component, null));
                        for (int i = 0; i < count; i++)
                        {
                            var item = getMethod.Invoke(component, new object[] { i });
                            var source = ReadTransformMember(item, "sourceTransform") ??
                                         ReadTransformMember(item, "SourceTransform");
                            if (source && !result.Contains(source)) result.Add(source);
                        }
                    }
                }
                catch { /* 診断補助なのでSDK差異では失敗させない */ }
            }
            return result;
        }

        private static void AddSource(List<Transform> result, object item)
        {
            if (item == null) return;
            var source = ReadTransformMember(item, "SourceTransform") ??
                         ReadTransformMember(item, "sourceTransform") ??
                         ReadTransformMember(item, "source");
            if (source && !result.Contains(source)) result.Add(source);
        }

        private static PropertyInfo FindIndexer(Type type)
        {
            foreach (var property in type.GetProperties(MemberFlags))
            {
                var parameters = property.GetIndexParameters();
                if (parameters.Length == 1 && parameters[0].ParameterType == typeof(int))
                    return property;
            }
            return null;
        }

        private static object ReadMember(object obj, string name)
        {
            if (obj == null) return null;
            var type = obj.GetType();
            try
            {
                var property = type.GetProperty(name, MemberFlags);
                if (property != null && property.GetIndexParameters().Length == 0)
                    return property.GetValue(obj, null);
                var field = type.GetField(name, MemberFlags);
                if (field != null) return field.GetValue(obj);
            }
            catch { }
            return null;
        }

        private static Transform ReadTransformMember(object obj, string name)
        {
            var value = ReadMember(obj, name);
            if (value is Transform transform) return transform;
            if (value is GameObject gameObject) return gameObject.transform;
            return null;
        }
    }
}
