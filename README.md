# Avatar Dynamics Optimizer (ADO)

Unity 上でアバターを非破壊に軽量化する Editor 拡張です。SHIKI™ Avatar Tools の一部として配布しています。
A non-destructive avatar optimizer for the Unity Editor, part of SHIKI™ Avatar Tools. (English summary below.)

> **β版（1.0.0-beta.1）です。** 使う前にプロジェクトをバックアップしてください。出力したアバターの揺れ物・コライダー・表情・Performance Rank は、VRChat の実機でも確認してください。現時点の検証は Unity Editor 上のものだけです。

## 主な機能

- **ポリゴン削減**：Burst 対応の辺収縮で削減します。UV・法線の分割部分（シーム）を一緒に縮約し、曲げた姿勢や BlendShape を適用した状態で割れが出たメッシュは、自動で元に戻します。
- **隠れた面の削除**：衣装の下に隠れた体の面を、複数の視点と姿勢で調べてから削除します。着脱やトグルで見える衣装は、遮蔽側から自動で除外します。
- **ボーン統合**：衣装・補助ボーンを親へまとめ、ウェイトを再配分します。PhysBone・Constraint・アニメーションで使われるボーンは保護します。
- **構造の整理**：
  - 使われていないオブジェクトの削除
  - BlendShape の整理（固定・差分ゼロの削除・同一シェイプの統合）
  - SkinnedMesh の統合
  - 未使用ボーンの整理
  - 互換 PhysBone の統合
- **テクスチャ・マテリアル**：
  - 未使用スロットの削除
  - 単色テクスチャの縮小と重複の統合
  - 等価マテリアルの統合と安全なアトラス化（Standard / lilToon / MToon）
- **目標ランク**：VRChat PC / Android の Performance Rank、Cluster、任意の予算から、必要な分だけ削る計画を作ります。
- **非破壊**：元のアバター・Prefab・Mesh・Material・AnimationClip は変更しません。結果は複製して出力します。

## 動作環境

- Unity 2022.3（検証環境 2022.3.22f1）
- 依存パッケージ
  - `com.shiki.avatar-tools-framework`（SHIKI Avatar Tools Framework）`^1.0.0-alpha.1`
  - `com.unity.burst` 1.8.21、`com.unity.collections` 2.5.7、`com.unity.mathematics` 1.3.2
- 任意：VRChat SDK（Avatars）と NDMF。導入されている場合だけ、ビルド時の連携が有効になります。

## 導入

VCC（VRChat Creator Companion）で、SHIKI の VPM リポジトリ `https://shikielectronics.github.io/vpm-repository/vpm.json` を追加して導入します。β版は Settings → Packages → Show Pre-Release Packages を有効にすると表示されます。

> ADO の導入には、SHIKI Avatar Tools Framework が必要です。Framework が VPM リポジトリで公開されるまで、ADO は VCC の一覧に掲載していません。

## 使い方

1. メニューの **Tools → SHIKI Avatar Tools → Avatar Dynamics Optimizer** を開きます。
2. 対象のアバターを選び、目標ランクまたは各ページ（ポリゴン・隠れた面・ボーン・構造・メッシュ別）で設定します。
3. 実行すると、複製したアバターを出力します。元のアバターは変更されません。

アバターに **Add Component → SHIKI Avatar Tools → Avatar Dynamics Optimizer** を付けると、VRChat SDK または NDMF のビルド時に、同じ設定で最適化できます。

## ライセンス

[MIT License](LICENSE.md) © 2026 zukki

---

## English

**Avatar Dynamics Optimizer** is a non-destructive avatar optimizer for the Unity Editor. It works on a copy of the avatar. The optimizations are:

- seam-safe polygon reduction with a crack check
- pose-checked removal of hidden faces
- bone merging
- cleanup of BlendShapes, SkinnedMeshes and PhysBones
- texture and material optimization
- a planner that targets a VRChat Performance Rank

- **Status:** beta (1.0.0-beta.1). Back up your project, and check the output in VRChat itself. So far it has been verified only in the Unity Editor.
- **Requirements:**
  - Unity 2022.3
  - SHIKI Avatar Tools Framework (`com.shiki.avatar-tools-framework`)
  - Burst, Collections, Mathematics
  - Optional: VRChat SDK and NDMF, for build-time integration
- **Open it from:** Tools → SHIKI Avatar Tools → Avatar Dynamics Optimizer.
- **License:** MIT.
