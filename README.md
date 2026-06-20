# VRChat Account Quick Switcher

VRChat SDK で複数アカウントを使うときに、毎回ログアウト → ログイン → 2FA をやり直さずに
**保存済みアカウントをワンクリックで切り替える** Unity Editor 拡張です。

> A Unity Editor extension that lets you switch between saved VRChat SDK accounts
> with one click — no repeated logout / login / 2FA. It only toggles the SDK's
> built-in *profile index*; it never stores or touches your credentials.

![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)
![Unity](https://img.shields.io/badge/Unity-Editor%20extension-black.svg)
![VRChat SDK](https://img.shields.io/badge/VRChat-SDK-blue.svg)

---

## 特長 / Features

- 🔁 **ワンクリック切り替え** — profile index を切り替えて SDK に認証情報を読み込ませるだけ。
- 🔒 **認証情報ゼロ保存** — パスワード・メール・トークン・Cookie・2FA を**一切保存しません**。
- 🧭 **初心者向け UI** — 日本語＋英語の文言、ウィザード、診断表示。
- 🛡️ **壊れにくい設計** — SDK へのアクセスは全て reflection で隔離。SDK が無くても/変わっても**コンパイルは壊れません**。
- 🚫 **ランタイム非混入** — `Assets/Editor/` 配下＋ `#if UNITY_EDITOR && !COMPILER_UDONSHARP` の二重ガードで、ビルドや UdonSharp に含まれません。

---

## インストール / Install

### A. .unitypackage で入れる（かんたん）
1. [VRChatAccountQuickSwitcher.unitypackage](VRChatAccountQuickSwitcher.unitypackage) をダウンロード。
2. Unity プロジェクトにドラッグ＆ドロップしてインポート。
3. Unity がコンパイルし終わったら、メニュー **`VRChat SDK > Account Quick Switcher`** を開く。

### B. ソースを直接置く
1. `Assets/Editor/VRChatAccountQuickSwitcher.cs` をプロジェクトの `Assets/Editor/` に置く。
2. コンパイル後、メニュー **`VRChat SDK > Account Quick Switcher`** を開く。

---

## 安全性 — 何を保存し、何を保存しないか / Safety

### このツールが保存するもの（認証情報ゼロ）
- `profileIndex` に対する**ローカル表示ラベル**（あなたが付ける別名）
- `profileIndex` に対する**ローカルメモ**
- **最後に選択した `profileIndex`**（再コンパイル後の復元用）

保存先（Git 管理されにくい場所）:
- ラベル / メモ → `<Project>/UserSettings/VRChatAccountQuickSwitcher.json`
- 最後の profileIndex → `EditorPrefs`（プロジェクト単位キー）

### このツールが**絶対に保存しない / 行わない**もの
- ❌ パスワード / メールアドレス / 認証トークン / Cookie / 2FA コードの保存
- ❌ VRChat API への自前ログイン処理
- ❌ 認証回避 / 2FA 回避 / トークン抽出 / アカウント共有支援

実際の認証情報は **VRChat SDK が暗号化して保存している領域**にあり、このツールはそれを
**読み書きせず**、ただ「どの profile index を使うか」を SDK に切り替えさせるだけです。

---

## 使い方・詳細

詳しい使い方、検出方式の違い（SecurePlayerPrefs の有無）、既知の制限、トラブルシュートは
[**詳細ドキュメント**](Assets/Editor/VRChatAccountQuickSwitcher_README.md) を参照してください。

---

## 既知の制限 / Known limitations

- **SDK 内部 API への依存**: `VRC.Core.ApiCredentials` / `SecurePlayerPrefs` / `APIUser` を reflection で利用。
  SDK が大きく変わると機能しなくなる可能性がありますが、その場合も**コンパイルは壊れず**、診断にエラー理由を表示します。
- 検証は構文・API 整合の静的チェックまで。**実機 Unity での最終確認は導入環境で行ってください**。

---

## ライセンス / License

[MIT License](LICENSE) © 2026 octopusv
