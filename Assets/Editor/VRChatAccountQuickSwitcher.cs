// =============================================================================
//  VRChat Account Quick Switcher
//  VRChat アカウント クイック切り替えツール (Unity Editor 拡張)
// -----------------------------------------------------------------------------
//  目的 / Purpose:
//    VRChat SDK で複数アカウントを使うとき、毎回ログアウト → ログイン → 2FA を
//    やり直すのは面倒です。VRChat SDK が "すでに" 保存している複数プロファイル
//    (profile index) 機能だけを使って、保存済みアカウントをワンクリックで
//    切り替えられるようにします。
//
//  安全方針 / Safety policy (重要):
//    - パスワード / メールアドレス / 認証トークン / Cookie / 2FA コードを
//      このツールでは「絶対に」自前保存しません。
//    - VRChat API への自前ログイン処理は実装しません。
//    - 認証回避 / 2FA 回避 / トークン抽出 / アカウント共有支援は行いません。
//    - 利用するのは VRChat SDK が元々持っている "profile index" による
//      複数プロファイル保存機能のみです (= SDK が暗号化保存した認証情報を
//      SDK 自身に切り替えさせるだけ)。
//    - このツールが自前で保存してよいのは次の 3 つだけです:
//        (1) profileIndex に対するローカル表示ラベル (ユーザーが付ける別名)
//        (2) ローカルメモ
//        (3) 最後に選択した profileIndex
//      これらに認証情報は一切含みません。
//    - 保存先は Git 管理されにくい場所:
//        - ラベル / メモ           => <Project>/UserSettings/VRChatAccountQuickSwitcher.json
//        - 最後の profileIndex     => EditorPrefs (プロジェクト単位キー)
//
//  実装方針 / Implementation notes:
//    - SDK 内部 API は将来変わる可能性があるため、SDK へのアクセスは
//      すべて reflection で行い、VrcSdkBridge クラス 1 つに隔離しています。
//    - using VRC.Core; は書きません。SDK が無い環境でもコンパイルが通り、
//      Unity プロジェクト全体を壊しません (機能は "SDK 未検出" 表示になります)。
//    - すべて try/catch・null チェック・型存在チェックで保護します。
//    - Editor 専用。UdonSharp のコンパイル対象に入らないようガードします。
//
//  ファイル配置: Assets/Editor/VRChatAccountQuickSwitcher.cs
// =============================================================================

// Editor 専用 + UdonSharp コンパイル時は丸ごと無効化する二重ガード。
#if UNITY_EDITOR && !COMPILER_UDONSHARP

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;

// 衝突しにくい namespace。
namespace Anon.VRChatTools.AccountQuickSwitcher.EditorExt
{
    // =========================================================================
    //   profile index 1 件分の情報 (UI 表示用の素朴な DTO)
    // =========================================================================
    internal sealed class ProfileEntry
    {
        public int ProfileIndex;          // SDK の profile index
        public string HumanName;          // SDK が保存している humanName (取得できれば)
        public string LocalLabel;         // このツールがローカル保存した別名 (任意)
        public string LocalNote;          // このツールがローカル保存したメモ (任意)
        public bool HasStoredAccount;     // この index に SDK 保存アカウントがありそうか
    }

    // =========================================================================
    //  現在ログイン中ユーザーの情報 (取得できた範囲で)
    // =========================================================================
    internal sealed class CurrentUserInfo
    {
        public bool IsLoggedIn;
        public string DisplayName;
        public string Username;
        public int ProfileIndex = -1;
    }

    // #########################################################################
    //  ローカル保存 (ラベル / メモ / 最後の profileIndex)
    //  --- 認証情報は一切保存しない。Git 管理されにくい場所に置く。 ---
    // #########################################################################
    internal static class ProfileLabelStore
    {
        // UserSettings/ 配下は Unity 標準で .gitignore されやすい (Git 管理されにくい)。
        private const string RelativePath = "UserSettings/VRChatAccountQuickSwitcher.json";

        // 最後に選択した profileIndex は EditorPrefs に保存 (プロジェクト単位で分離)。
        private static string LastIndexKey
        {
            // PlayerSettings.productGUID でプロジェクトごとにキーを分け、
            // 別プロジェクトの値と混ざらないようにする。
            get { return "VRChatAccountQuickSwitcher.LastProfileIndex." + PlayerSettings.productGUID; }
        }

        // JsonUtility は Dictionary を直接シリアライズできないため、
        // 並列リストを持つ [Serializable] コンテナを使う。
        [Serializable]
        private sealed class LabelRecord
        {
            public int profileIndex;
            public string label;
            public string note;
            // SDK の SecurePlayerPrefs が使えない環境向けに、
            // ログイン中に見えた「表示名」をローカルにキャッシュする。
            // ※認証情報ではなく、公開プロフィール名のみ。
            public string cachedName;
        }

        [Serializable]
        private sealed class LabelFile
        {
            public List<LabelRecord> records = new List<LabelRecord>();
        }

        private static string AbsolutePath
        {
            get
            {
                // Application.dataPath は <Project>/Assets を指すので、その親が Project ルート。
                string projectRoot = Directory.GetParent(Application.dataPath).FullName;
                return Path.Combine(projectRoot, RelativePath);
            }
        }

        private static LabelFile LoadFile()
        {
            try
            {
                string path = AbsolutePath;
                if (!File.Exists(path))
                    return new LabelFile();

                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrEmpty(json))
                    return new LabelFile();

                LabelFile parsed = JsonUtility.FromJson<LabelFile>(json);
                return parsed ?? new LabelFile();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AccountQuickSwitcher] ラベルファイルの読み込みに失敗しました: " + e.Message);
                return new LabelFile();
            }
        }

        private static void SaveFile(LabelFile file)
        {
            try
            {
                string path = AbsolutePath;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string json = JsonUtility.ToJson(file, true);
                File.WriteAllText(path, json, Encoding.UTF8);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AccountQuickSwitcher] ラベルファイルの保存に失敗しました: " + e.Message);
            }
        }

        public static string GetLabel(int profileIndex)
        {
            LabelFile file = LoadFile();
            foreach (LabelRecord r in file.records)
                if (r.profileIndex == profileIndex)
                    return r.label;
            return null;
        }

        public static string GetNote(int profileIndex)
        {
            LabelFile file = LoadFile();
            foreach (LabelRecord r in file.records)
                if (r.profileIndex == profileIndex)
                    return r.note;
            return null;
        }

        public static void SetLabel(int profileIndex, string label)
        {
            LabelFile file = LoadFile();
            LabelRecord found = null;
            foreach (LabelRecord r in file.records)
                if (r.profileIndex == profileIndex) { found = r; break; }

            if (found == null)
            {
                found = new LabelRecord { profileIndex = profileIndex };
                file.records.Add(found);
            }
            found.label = label;
            SaveFile(file);
        }

        public static void SetNote(int profileIndex, string note)
        {
            LabelFile file = LoadFile();
            LabelRecord found = null;
            foreach (LabelRecord r in file.records)
                if (r.profileIndex == profileIndex) { found = r; break; }

            if (found == null)
            {
                found = new LabelRecord { profileIndex = profileIndex };
                file.records.Add(found);
            }
            found.note = note;
            SaveFile(file);
        }

        // ログイン中に見えた表示名をローカルにキャッシュ (SecurePlayerPrefs が無い環境向け)。
        public static string GetCachedName(int profileIndex)
        {
            LabelFile file = LoadFile();
            foreach (LabelRecord r in file.records)
                if (r.profileIndex == profileIndex)
                    return r.cachedName;
            return null;
        }

        public static void SetCachedName(int profileIndex, string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            LabelFile file = LoadFile();
            LabelRecord found = null;
            foreach (LabelRecord r in file.records)
                if (r.profileIndex == profileIndex) { found = r; break; }

            if (found == null)
            {
                found = new LabelRecord { profileIndex = profileIndex };
                file.records.Add(found);
            }
            if (found.cachedName == name) return; // 変化なしなら書かない
            found.cachedName = name;
            SaveFile(file);
        }

        // ローカルに記録がある (ラベル/メモ/キャッシュ名のいずれか) profile index 一覧。
        public static List<int> GetKnownIndices()
        {
            List<int> result = new List<int>();
            LabelFile file = LoadFile();
            foreach (LabelRecord r in file.records)
            {
                bool has = !string.IsNullOrEmpty(r.label)
                           || !string.IsNullOrEmpty(r.note)
                           || !string.IsNullOrEmpty(r.cachedName);
                if (has && !result.Contains(r.profileIndex))
                    result.Add(r.profileIndex);
            }
            return result;
        }

        public static int GetLastProfileIndex()
        {
            return EditorPrefs.GetInt(LastIndexKey, 0);
        }

        // 復元すべき記録が実際に保存されているか (未保存なら復元しない)。
        public static bool HasLastProfileIndex()
        {
            return EditorPrefs.HasKey(LastIndexKey);
        }

        public static void SetLastProfileIndex(int index)
        {
            EditorPrefs.SetInt(LastIndexKey, index);
        }

        public static string GetStorageDescription()
        {
            return "ラベル/メモ: " + AbsolutePath + "\n最後のprofileIndex: EditorPrefs[" + LastIndexKey + "]";
        }

        // このツールがローカルに保存した記録を「すべて」消す。
        //  (ラベル/メモ/キャッシュ名の JSON + 最後の profileIndex の EditorPrefs)
        //  SDK の認証情報には一切触れない。
        public static void ClearAllLocalData()
        {
            try
            {
                if (File.Exists(AbsolutePath))
                    File.Delete(AbsolutePath);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AccountQuickSwitcher] ローカルデータ削除に失敗: " + e.Message);
            }
            EditorPrefs.DeleteKey(LastIndexKey);
        }

        // 指定 index のローカル記録 (ラベル/メモ/キャッシュ名) だけを消す。
        public static void ClearRecord(int profileIndex)
        {
            LabelFile file = LoadFile();
            file.records.RemoveAll(r => r.profileIndex == profileIndex);
            SaveFile(file);
        }

        // 指定 index のキャッシュ名だけを消す (ラベル/メモは残す)。
        public static void ClearCachedName(int profileIndex)
        {
            LabelFile file = LoadFile();
            foreach (LabelRecord r in file.records)
                if (r.profileIndex == profileIndex)
                    r.cachedName = null;
            SaveFile(file);
        }
    }

    // #########################################################################
    //  VrcSdkBridge
    //  --- VRChat SDK 内部 API への依存をすべてここに隔離する ---
    //  すべて reflection。型が無ければ "未検出" として安全に振る舞う。
    // #########################################################################
    internal sealed class VrcSdkBridge
    {
        // ---- 診断用ログ (Diagnostics 折りたたみに表示) ----
        public readonly List<string> DiagnosticLog = new List<string>();
        public readonly List<string> FoundTypes = new List<string>();

        // ---- reflection で解決したメンバ群 ----
        private Type _apiCredentialsType;     // VRC.Core.ApiCredentials
        private Type _securePlayerPrefsType;  // VRC.Core.SecurePlayerPrefs
        private Type _apiUserType;            // VRC.Core.APIUser

        public bool SdkAvailable { get; private set; }
        public string SdkVersion { get; private set; }

        // ---- 「メイン(初期)プロファイル」の概念 ----
        // このユーザーのSDK(VRCCore-Editor 1.0.0.0)では、普通にログインした
        // メインアカウントは profile index 0 ではなく「未設定(sentinel)」状態に
        // 保存されている。これを明示的な 0 番と混同しないよう、内部的には
        // DefaultProfile (= -1) という特別な番号で表す。
        public const int DefaultProfile = -1;

        // SDK が「未設定」を表すために index フィールドに入れている生の値 (uint)。
        // bridge 構築時 (まだ何も切り替えていない時) に捕捉しておき、
        // 「メインに戻す」操作でこの値を書き戻すために使う。
        private object _unsetIndexRawValue;   // 捕捉できた生値 (boxed)
        private bool _haveUnsetRawValue;      // 捕捉できたか

        // 候補となる型のフルネーム (SDK バージョン差をある程度吸収)。
        private static readonly string[] ApiCredentialsCandidates =
        {
            "VRC.Core.ApiCredentials",
        };
        private static readonly string[] SecurePlayerPrefsCandidates =
        {
            "VRC.Core.SecurePlayerPrefs",
        };
        private static readonly string[] ApiUserCandidates =
        {
            "VRC.Core.APIUser",
        };

        public VrcSdkBridge()
        {
            Initialize();
        }

        private void Log(string msg)
        {
            DiagnosticLog.Add(msg);
        }

        // 全ロード済みアセンブリから型名で検索 (using を避けるため Type.GetType ではなく走査)。
        private static Type FindType(string[] candidates, List<string> foundTypesOut)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (string name in candidates)
            {
                foreach (Assembly asm in assemblies)
                {
                    Type t;
                    try { t = asm.GetType(name, false); }
                    catch { t = null; }
                    if (t != null)
                    {
                        if (foundTypesOut != null && !foundTypesOut.Contains(name))
                            foundTypesOut.Add(name + "  (" + asm.GetName().Name + ")");
                        return t;
                    }
                }
            }
            return null;
        }

        private void Initialize()
        {
            try
            {
                _apiCredentialsType = FindType(ApiCredentialsCandidates, FoundTypes);
                _securePlayerPrefsType = FindType(SecurePlayerPrefsCandidates, FoundTypes);
                _apiUserType = FindType(ApiUserCandidates, FoundTypes);

                SdkAvailable = _apiCredentialsType != null;

                if (_apiCredentialsType != null)
                {
                    // アセンブリバージョンを SDK バージョンの代用として表示。
                    try
                    {
                        AssemblyName an = _apiCredentialsType.Assembly.GetName();
                        SdkVersion = an.Name + " " + an.Version;
                    }
                    catch { SdkVersion = "(version unknown)"; }
                }
                else
                {
                    SdkVersion = "(SDK 未検出)";
                }

                if (!SdkAvailable)
                    Log("VRC.Core.ApiCredentials 型が見つかりません。VRChat SDK (Worlds/Avatars) がインポートされているか確認してください。");

                // ★まだ何も切り替えていない今の index 生値を捕捉する。
                //   これが「未設定(sentinel)」なら = メインアカウントの状態。
                //   「メインに戻す」時にこの値を書き戻せるよう覚えておく。
                CaptureUnsetIndexIfPossible();
            }
            catch (Exception e)
            {
                Log("初期化中に例外: " + e);
                SdkAvailable = false;
            }
        }

        // 現在の index 生値が「未設定(sentinel)」なら捕捉する。
        private void CaptureUnsetIndexIfPossible()
        {
            try
            {
                object raw;
                if (!TryReadRawIndexObject(out raw) || raw == null) return;
                if (IsUnsetIndexValue(raw))
                {
                    _unsetIndexRawValue = raw;
                    _haveUnsetRawValue = true;
                    Log("メイン(初期)プロファイルの生index値を捕捉: " + raw + " (" + raw.GetType().Name + ")");
                }
            }
            catch (Exception e)
            {
                Log("未設定index捕捉で例外: " + e.Message);
            }
        }

        // index 生値が「未設定(sentinel)」かどうか。
        //  uint で巨大 (> 1,000,000) なら未設定とみなす。
        private static bool IsUnsetIndexValue(object raw)
        {
            if (raw == null) return false;
            try
            {
                if (raw is uint) return (uint)raw > 1000000u;
                long l = Convert.ToInt64(raw);
                return l < 0 || l > 1000000L;
            }
            catch { return false; }
        }

        // -------------------------------------------------------------------
        //  reflection ヘルパ
        // -------------------------------------------------------------------
        private const BindingFlags AllStatic =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags AllInstance =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        // 静的メソッドを名前 + 引数型で探して呼ぶ。失敗時は false。
        private bool TryInvokeStatic(Type type, string methodName, Type[] argTypes, object[] args, out object result)
        {
            result = null;
            if (type == null) return false;
            try
            {
                MethodInfo mi = (argTypes != null)
                    ? type.GetMethod(methodName, AllStatic, null, argTypes, null)
                    : type.GetMethod(methodName, AllStatic);
                if (mi == null) return false;
                result = mi.Invoke(null, args);
                return true;
            }
            catch (Exception e)
            {
                Log(type.Name + "." + methodName + " 呼び出しで例外: " + e.Message);
                return false;
            }
        }

        // 静的プロパティ or フィールドの値を取得。
        private bool TryGetStaticValue(Type type, string memberName, out object value)
        {
            value = null;
            if (type == null) return false;
            try
            {
                PropertyInfo pi = type.GetProperty(memberName, AllStatic);
                if (pi != null && pi.CanRead)
                {
                    value = pi.GetValue(null, null);
                    return true;
                }
                FieldInfo fi = type.GetField(memberName, AllStatic);
                if (fi != null)
                {
                    value = fi.GetValue(null);
                    return true;
                }
            }
            catch (Exception e)
            {
                Log(type.Name + "." + memberName + " 取得で例外: " + e.Message);
            }
            return false;
        }

        // インスタンスのプロパティ or フィールド値を取得。
        private static object GetInstanceValue(object instance, string memberName)
        {
            if (instance == null) return null;
            Type t = instance.GetType();
            try
            {
                PropertyInfo pi = t.GetProperty(memberName, AllInstance);
                if (pi != null && pi.CanRead)
                    return pi.GetValue(instance, null);
                FieldInfo fi = t.GetField(memberName, AllInstance);
                if (fi != null)
                    return fi.GetValue(instance);
            }
            catch
            {
                // 取得失敗は無視 (null 扱い)。
            }
            return null;
        }

        // 静的プロパティ or フィールドに値を書く (best-effort)。
        private bool TrySetStaticValue(Type type, string memberName, object value)
        {
            if (type == null) return false;
            try
            {
                PropertyInfo pi = type.GetProperty(memberName, AllStatic);
                if (pi != null && pi.CanWrite)
                {
                    pi.SetValue(null, value, null);
                    return true;
                }
                FieldInfo fi = type.GetField(memberName, AllStatic);
                if (fi != null)
                {
                    fi.SetValue(null, value);
                    return true;
                }
            }
            catch (Exception e)
            {
                Log(type.Name + "." + memberName + " 書き込みで例外: " + e.Message);
            }
            return false;
        }

        // Action<T> を「引数を無視して cb() を呼ぶだけ」のデリゲートにするための
        // 汎用ヘルパ (reflection で T を指定して生成する)。
        private static Action<T> MakeIgnoringAction<T>(Action cb)
        {
            return _ => { if (cb != null) cb(); };
        }

        // 任意の Action<T> 型デリゲートを生成する (T は実行時型)。
        // InitialFetchCurrentUser のコールバック引数を作るのに使う。
        private Delegate BuildIgnoringDelegate(Type delegateType, Action cb)
        {
            try
            {
                if (delegateType != null && delegateType.IsGenericType &&
                    delegateType.GetGenericTypeDefinition() == typeof(Action<>))
                {
                    Type tArg = delegateType.GetGenericArguments()[0];
                    MethodInfo mk = typeof(VrcSdkBridge)
                        .GetMethod("MakeIgnoringAction", BindingFlags.NonPublic | BindingFlags.Static)
                        .MakeGenericMethod(tArg);
                    return (Delegate)mk.Invoke(null, new object[] { cb });
                }
            }
            catch (Exception e)
            {
                Log("コールバックデリゲート生成で例外: " + e.Message);
            }
            return null;
        }

        // -------------------------------------------------------------------
        //  profile index の取得 / 設定
        // -------------------------------------------------------------------

        // index フィールド / GetProfileIndex() の「生の値(boxed)」を読む。
        private bool TryReadRawIndexObject(out object raw)
        {
            raw = null;
            object result;
            if (TryInvokeStatic(_apiCredentialsType, "GetProfileIndex", Type.EmptyTypes, null, out result))
            {
                raw = result;
                return raw != null;
            }
            object idxVal;
            if (TryGetStaticValue(_apiCredentialsType, "index", out idxVal))
            {
                raw = idxVal;
                return raw != null;
            }
            return false;
        }

        // 現在の profile index を取得。
        //  - 未設定(sentinel) = メインアカウント → DefaultProfile (-1) を返す。
        //  - このSDKでは 0 も「メイン(未設定)と等価」なので DefaultProfile 扱い。
        //  - 1 以上 = その番号を返す。
        public int GetCurrentProfileIndex()
        {
            object raw;
            if (TryReadRawIndexObject(out raw) && raw != null)
            {
                if (IsUnsetIndexValue(raw))
                    return DefaultProfile;            // メイン(初期)プロファイル
                int v;
                if (TryToExplicitInt(raw, out v))
                    return v <= 0 ? DefaultProfile : v;  // 0 はメイン扱い (独立スロットにしない)
            }
            // 読めなければローカル保存値 (なければ DefaultProfile)。
            return ProfileLabelStore.HasLastProfileIndex()
                ? ProfileLabelStore.GetLastProfileIndex()
                : DefaultProfile;
        }

        // 未設定でない (= 明示的な番号の) 生値を int に変換する。
        private static bool TryToExplicitInt(object o, out int value)
        {
            value = 0;
            if (o == null) return false;
            try
            {
                if (o is uint) { value = (int)(uint)o; return true; }
                value = (int)Convert.ToInt64(o);
                return true;
            }
            catch { return false; }
        }

        // 直近で profile index 設定に使った手段 (診断表示用)。
        public string LastSetProfileMethod = "(未実行)";

        // profile index を SDK に設定する。複数の手段を順に試す。
        public bool TrySetProfileIndex(int index, out string error)
        {
            error = null;
            if (_apiCredentialsType == null)
            {
                error = "VRChat SDK (ApiCredentials) が見つからないため切り替えできません。";
                LastSetProfileMethod = "失敗 (ApiCredentials 型なし)";
                return false;
            }

            try
            {
                // ★ DefaultProfile (メイン/初期) への復帰:
                //   SDK に「未設定(sentinel)」状態を書き戻す。
                //   SetProfileIndex(0) ではメインから離れてしまうため使わない。
                if (index == DefaultProfile)
                {
                    return TryRestoreDefaultProfile(out error);
                }

                // 第一候補: ApiCredentials.SetProfileIndex(uint)
                MethodInfo setUint = _apiCredentialsType.GetMethod(
                    "SetProfileIndex", AllStatic, null, new[] { typeof(uint) }, null);
                if (setUint != null)
                {
                    setUint.Invoke(null, new object[] { (uint)Mathf.Max(0, index) });
                    LastSetProfileMethod = "SetProfileIndex(uint)";
                    return true;
                }

                // 第二候補: ApiCredentials.SetProfileIndex(int)
                MethodInfo setInt = _apiCredentialsType.GetMethod(
                    "SetProfileIndex", AllStatic, null, new[] { typeof(int) }, null);
                if (setInt != null)
                {
                    setInt.Invoke(null, new object[] { Mathf.Max(0, index) });
                    LastSetProfileMethod = "SetProfileIndex(int)";
                    return true;
                }

                // 第三候補 (reflection フォールバック): 静的 "index" を直接書く。
                // これは SDK 公式 API では無いため、ログイン保存に効かない可能性がある。
                PropertyInfo pi = _apiCredentialsType.GetProperty("index", AllStatic);
                if (pi != null && pi.CanWrite)
                {
                    object boxed = ConvertToMemberType(pi.PropertyType, index);
                    pi.SetValue(null, boxed, null);
                    LastSetProfileMethod = "プロパティ index (フォールバック・効かない可能性あり)";
                    return true;
                }
                FieldInfo fi = _apiCredentialsType.GetField("index", AllStatic);
                if (fi != null)
                {
                    object boxed = ConvertToMemberType(fi.FieldType, index);
                    fi.SetValue(null, boxed);
                    LastSetProfileMethod = "フィールド index (フォールバック・効かない可能性あり)";
                    return true;
                }

                error = "ApiCredentials に SetProfileIndex / index が見つかりませんでした。SDK のバージョンが変わった可能性があります。";
                LastSetProfileMethod = "失敗 (該当メンバなし)";
                return false;
            }
            catch (Exception e)
            {
                error = "profile index の設定中に例外が発生しました: " + e.Message;
                LastSetProfileMethod = "例外: " + e.Message;
                Log(error);
                return false;
            }
        }

        // メイン(初期)プロファイルへ戻す。
        //  このSDKでは SetProfileIndex(0) が「未設定(sentinel)状態 = メイン」に戻す
        //  ことが実証済み (手動で0を入れると raw が『読み取れません』= 未設定 になる)。
        //  よって公式 API である SetProfileIndex(0) を正規ルートにする。
        //  それが無い SDK 版のために、捕捉済み sentinel 値の直書きをフォールバックにする。
        private bool TryRestoreDefaultProfile(out string error)
        {
            error = null;
            try
            {
                // 正規ルート: SetProfileIndex(0) → メイン(未設定)へ。
                MethodInfo setUint = _apiCredentialsType.GetMethod(
                    "SetProfileIndex", AllStatic, null, new[] { typeof(uint) }, null);
                if (setUint != null)
                {
                    setUint.Invoke(null, new object[] { (uint)0 });
                    LastSetProfileMethod = "メイン復帰: SetProfileIndex(0)";
                    return true;
                }
                MethodInfo setInt = _apiCredentialsType.GetMethod(
                    "SetProfileIndex", AllStatic, null, new[] { typeof(int) }, null);
                if (setInt != null)
                {
                    setInt.Invoke(null, new object[] { 0 });
                    LastSetProfileMethod = "メイン復帰: SetProfileIndex(0:int)";
                    return true;
                }

                // フォールバック: 捕捉済みの未設定値 (無ければ uint.MaxValue) を index に直書き。
                object valueToWrite = _haveUnsetRawValue ? _unsetIndexRawValue : (object)uint.MaxValue;
                FieldInfo fi = _apiCredentialsType.GetField("index", AllStatic);
                if (fi != null)
                {
                    object boxed = (valueToWrite.GetType() == fi.FieldType)
                        ? valueToWrite
                        : Convert.ChangeType(valueToWrite, fi.FieldType);
                    fi.SetValue(null, boxed);
                    LastSetProfileMethod = "メイン復帰: index に未設定値を直書き(フォールバック)";
                    return true;
                }

                error = "メインプロファイルへ戻す手段が見つかりませんでした。";
                LastSetProfileMethod = "失敗 (該当メンバなし)";
                return false;
            }
            catch (Exception e)
            {
                error = "メインプロファイルへの復帰中に例外: " + e.Message;
                LastSetProfileMethod = "例外: " + e.Message;
                Log(error);
                return false;
            }
        }

        // SDK の profile index を診断表示用の文字列にする。
        //  未設定(メイン)・明示番号・読めない、を区別して返す。
        public string GetRawIndexDisplay()
        {
            object raw;
            if (!TryReadRawIndexObject(out raw) || raw == null)
                return "読み取れません (SDKが公開していない)";
            if (IsUnsetIndexValue(raw))
                return "未設定 = メイン(初期)プロファイル  [生値: " + raw + "]";
            int v;
            if (TryToExplicitInt(raw, out v))
                return v + "  [生値: " + raw + "]";
            return "不明 [生値: " + raw + "]";
        }

        // 現在の番号を人間向け文字列で返す (-1=メイン)。
        public string DescribeProfileIndex(int index)
        {
            return index == DefaultProfile ? "メイン(初期)" : index.ToString();
        }

        // ApiCredentials.Clear() を呼び、メモリ上のログイン状態をクリアする
        // (新しいアカウントでログインし直すための「ログアウト」相当)。
        public bool TryClearCredentials(out string error)
        {
            error = null;
            object result;
            if (TryInvokeStatic(_apiCredentialsType, "Clear", Type.EmptyTypes, null, out result))
                return true;
            error = "ApiCredentials.Clear() を呼べませんでした (この SDK 版には無いか、引数が異なります)。";
            Log(error);
            return false;
        }

        // 現在のプロファイルの「SDK 保存ログイン」を消す = ログアウト。
        //  ApiCredentials.Clear() で保存済み認証を消し、CurrentUser キャッシュも消す。
        //  ※破壊的: この枠のアカウントは再ログインが必要になる。
        public bool TryLogoutCurrentProfile(out string error)
        {
            bool cleared = TryClearCredentials(out error);
            TryClearCurrentUser();
            return cleared;
        }

        // この SDK バージョンに期待するメンバが実在するかの一覧 (診断用)。
        // これを見れば「なぜ切り替えが効かないか」が分かる。
        public List<string> GetApiInventory()
        {
            List<string> list = new List<string>();
            if (_apiCredentialsType == null)
            {
                list.Add("ApiCredentials: 型が見つからない");
                return list;
            }

            list.Add("ApiCredentials.SetProfileIndex(uint): " + HasMethod(_apiCredentialsType, "SetProfileIndex", typeof(uint)));
            list.Add("ApiCredentials.SetProfileIndex(int): " + HasMethod(_apiCredentialsType, "SetProfileIndex", typeof(int)));
            list.Add("ApiCredentials.GetProfileIndex(): " + HasMethod(_apiCredentialsType, "GetProfileIndex"));
            list.Add("ApiCredentials.index (prop/field): " + HasMember(_apiCredentialsType, "index"));
            list.Add("ApiCredentials.Load(): " + HasMethod(_apiCredentialsType, "Load"));
            list.Add("ApiCredentials.Clear(): " + HasMethod(_apiCredentialsType, "Clear"));
            list.Add("SecurePlayerPrefs: " + (_securePlayerPrefsType != null ? "あり" : "なし"));
            list.Add("APIUser: " + (_apiUserType != null ? "あり" : "なし"));
            return list;
        }

        private static string HasMethod(Type t, string name, params Type[] argTypes)
        {
            try
            {
                MethodInfo mi = (argTypes != null && argTypes.Length > 0)
                    ? t.GetMethod(name, AllStatic, null, argTypes, null)
                    : t.GetMethod(name, AllStatic);
                return mi != null ? "あり ✓" : "なし ✗";
            }
            catch { return "判定不能"; }
        }

        private static string HasMember(Type t, string name)
        {
            try
            {
                if (t.GetProperty(name, AllStatic) != null) return "あり ✓ (プロパティ)";
                if (t.GetField(name, AllStatic) != null) return "あり ✓ (フィールド)";
                return "なし ✗";
            }
            catch { return "判定不能"; }
        }

        private static object ConvertToMemberType(Type targetType, int value)
        {
            if (targetType == typeof(uint)) return (uint)Mathf.Max(0, value);
            if (targetType == typeof(int)) return value;
            if (targetType == typeof(long)) return (long)value;
            return Convert.ChangeType(value, targetType);
        }

        // ApiCredentials.Load() を呼び、保存済み認証情報を SDK 側に読み込ませる。
        public bool TryLoadCredentials(out string error)
        {
            error = null;
            object result;
            if (TryInvokeStatic(_apiCredentialsType, "Load", Type.EmptyTypes, null, out result))
                return true;

            // Load() が無い SDK 版でも致命的ではないので警告のみ。
            error = "ApiCredentials.Load() を呼べませんでした (この SDK 版には無いか、引数が異なります)。切り替え自体は profile index 設定で行われます。";
            Log(error);
            return false;
        }

        // -------------------------------------------------------------------
        //  humanName (SDK が保存しているアカウント表示名) の取得
        //  SecurePlayerPrefs から読む。認証トークン等は読まない。
        // -------------------------------------------------------------------

        // 指定 index の humanName を取得 (取得できなければ null)。
        public string GetHumanNameForIndex(int index)
        {
            if (_securePlayerPrefsType == null)
                return null;

            // SDK は profile index 0 を suffix 無し、1 以降を suffix 付きで保存する
            // 実装が多い。複数の候補キーを順に試す。
            // DefaultProfile(-1) と 0 は suffix 無しキー (メイン/初期)。
            string[] keyCandidates = (index <= 0)
                ? new[] { "humanName", "humanName0" }
                : new[] { "humanName" + index, "humanName" };

            foreach (string key in keyCandidates)
            {
                string val = SecureGetString(key);
                if (!string.IsNullOrEmpty(val))
                    return val;
            }
            return null;
        }

        // SecurePlayerPrefs.GetString を安全に呼ぶ (HasKey で存在確認してから)。
        private string SecureGetString(string key)
        {
            if (_securePlayerPrefsType == null) return null;
            try
            {
                // HasKey(string) があれば先に確認。
                MethodInfo hasKey = _securePlayerPrefsType.GetMethod(
                    "HasKey", AllStatic, null, new[] { typeof(string) }, null);
                if (hasKey != null)
                {
                    object has = hasKey.Invoke(null, new object[] { key });
                    if (has is bool && !(bool)has)
                        return null;
                }

                // GetString(string, string) を試す (デフォルト値付き)。
                MethodInfo get2 = _securePlayerPrefsType.GetMethod(
                    "GetString", AllStatic, null, new[] { typeof(string), typeof(string) }, null);
                if (get2 != null)
                {
                    object r = get2.Invoke(null, new object[] { key, null });
                    return r as string;
                }

                // GetString(string) を試す。
                MethodInfo get1 = _securePlayerPrefsType.GetMethod(
                    "GetString", AllStatic, null, new[] { typeof(string) }, null);
                if (get1 != null)
                {
                    object r = get1.Invoke(null, new object[] { key });
                    return r as string;
                }
            }
            catch (Exception e)
            {
                // 復号失敗等は静かに無視 (humanName が無いだけ)。
                Log("SecurePlayerPrefs.GetString(\"" + key + "\") で例外: " + e.Message);
            }
            return null;
        }

        // -------------------------------------------------------------------
        //  現在ログイン中のユーザー情報
        // -------------------------------------------------------------------
        public CurrentUserInfo GetCurrentUser()
        {
            CurrentUserInfo info = new CurrentUserInfo();
            info.ProfileIndex = GetCurrentProfileIndex();

            // humanName をローカル識別の補助として読む。
            string human = GetHumanNameForIndex(info.ProfileIndex);

            // APIUser.CurrentUser があれば displayName / username を取る。
            object currentUser = null;
            object cu;
            if (TryGetStaticValue(_apiUserType, "CurrentUser", out cu))
                currentUser = cu;

            if (currentUser != null)
            {
                info.DisplayName = GetInstanceValue(currentUser, "displayName") as string;
                info.Username = GetInstanceValue(currentUser, "username") as string;

                // id があり、空でなければログイン済みとみなす。
                object id = GetInstanceValue(currentUser, "id");
                string idStr = id as string;
                info.IsLoggedIn = !string.IsNullOrEmpty(idStr)
                                  || !string.IsNullOrEmpty(info.DisplayName);
            }

            // displayName が取れなければ humanName で代用表示。
            if (string.IsNullOrEmpty(info.DisplayName) && !string.IsNullOrEmpty(human))
                info.DisplayName = human;

            // それでも無ければ、ローカルにキャッシュした表示名で代用。
            if (string.IsNullOrEmpty(info.DisplayName))
            {
                string cached = ProfileLabelStore.GetCachedName(info.ProfileIndex);
                if (!string.IsNullOrEmpty(cached))
                    info.DisplayName = cached;
            }

            // IsLoggedIn の追加判定: APIUser.IsLoggedIn 静的プロパティがあれば優先。
            object loggedInObj;
            if (TryGetStaticValue(_apiUserType, "IsLoggedIn", out loggedInObj) && loggedInObj is bool)
                info.IsLoggedIn = (bool)loggedInObj;

            return info;
        }

        // APIUser.CurrentUser を null にして「ログイン中ユーザー」キャッシュを消す。
        // (プロファイル切替後に前のアカウントが残って見えないようにする best-effort)
        public void TryClearCurrentUser()
        {
            try { TrySetStaticValue(_apiUserType, "CurrentUser", null); }
            catch { /* 失敗は無視 */ }
        }

        // 保存済み認証で「現在ユーザー」を取り直す。
        //  profile index を切り替えただけでは APIUser.CurrentUser は前のアカウントの
        //  ままなので、これを呼んで新しいプロファイルのアカウントへ更新する。
        //  ネットワーク非同期。完了時 (成功/失敗どちらでも) onComplete が呼ばれる。
        public bool TryFetchCurrentUser(Action onComplete, out string error)
        {
            error = null;
            if (_apiUserType == null)
            {
                error = "APIUser 型が見つかりません。";
                return false;
            }
            try
            {
                MethodInfo mi = _apiUserType.GetMethod("InitialFetchCurrentUser", AllStatic);
                if (mi == null)
                {
                    error = "APIUser.InitialFetchCurrentUser が見つかりません (この SDK 版には無い)。";
                    Log(error);
                    return false;
                }

                ParameterInfo[] ps = mi.GetParameters();
                object[] args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    Delegate d = BuildIgnoringDelegate(ps[i].ParameterType, onComplete);
                    if (d == null)
                    {
                        error = "コールバック型を構築できませんでした: " + ps[i].ParameterType.Name +
                                " (SDK のシグネチャが想定と異なります)";
                        Log(error);
                        return false;
                    }
                    args[i] = d;
                }

                mi.Invoke(null, args);
                return true;
            }
            catch (Exception e)
            {
                error = "InitialFetchCurrentUser 呼び出しで例外: " + e.Message;
                Log(error);
                return false;
            }
        }

        // -------------------------------------------------------------------
        //  保存済みプロファイルの列挙
        //  検出ソースは 2 つ:
        //    (A) SecurePlayerPrefs があれば humanName を読む (自動検出)
        //    (B) 無ければ、ローカルに覚えた表示名キャッシュ + 現在の index で代用
        //  currentIndex は必ず一覧に含める。
        // -------------------------------------------------------------------
        public List<ProfileEntry> EnumerateProfiles(int maxProbe, int currentIndex)
        {
            // 表示対象の index 集合を作る (重複なし・昇順)。
            SortedSet<int> indices = new SortedSet<int>();
            // メイン(初期)プロファイルは常に一覧の先頭に入れる。
            indices.Add(DefaultProfile);
            indices.Add(currentIndex);
            foreach (int i in ProfileLabelStore.GetKnownIndices()) indices.Add(i);

            // SecurePlayerPrefs が使える環境なら、humanName で自動検出も行う。
            if (_securePlayerPrefsType != null)
            {
                for (int i = 0; i < maxProbe; i++)
                    if (!string.IsNullOrEmpty(GetHumanNameForIndex(i)))
                        indices.Add(i);
            }

            List<ProfileEntry> list = new List<ProfileEntry>();
            foreach (int i in indices)
            {
                string human = GetHumanNameForIndex(i);          // 無い環境では null
                string cached = ProfileLabelStore.GetCachedName(i); // ローカルキャッシュ名
                string label = ProfileLabelStore.GetLabel(i);
                string note = ProfileLabelStore.GetNote(i);

                // 表示用の humanName: SDK 値が無ければキャッシュ名で代用。
                string shownHuman = !string.IsNullOrEmpty(human) ? human : cached;

                list.Add(new ProfileEntry
                {
                    ProfileIndex = i,
                    HumanName = shownHuman,
                    LocalLabel = label,
                    LocalNote = note,
                    HasStoredAccount = !string.IsNullOrEmpty(shownHuman),
                });
            }
            return list;
        }

        // 「別アカウント追加」用の空き profile index を返す。
        //  - 現在の index は避ける (上書き防止)。
        //  - SecurePlayerPrefs が使えるなら humanName が空の枠を、
        //    使えないならローカル既知でない枠を返す。
        public int FindFirstUnusedProfileIndex(int maxProbe, int currentIndex)
        {
            List<int> known = ProfileLabelStore.GetKnownIndices();
            // 明示プロファイルは 1 番から始める。
            //  (このSDKでは 0 番が「メイン(初期)」と紛らわしく、メインは未設定状態に
            //   保存されているため、新規アカウントは 1,2,3... に分けるのが安全)
            for (int i = 1; i < maxProbe; i++)
            {
                if (i == currentIndex) continue;             // 現在の枠は使わない
                if (known.Contains(i)) continue;             // ローカル既知は埋まっている扱い
                if (_securePlayerPrefsType != null &&
                    !string.IsNullOrEmpty(GetHumanNameForIndex(i)))
                    continue;                                // SDK 的に埋まっている
                return i;
            }
            // 全部埋まっていれば現在の次 (最低でも 1)。
            int fallback = currentIndex + 1;
            return fallback < 1 ? 1 : fallback;
        }

        // -------------------------------------------------------------------
        //  VRChat SDK Control Panel を開く (メニュー経由・バージョン非依存)
        // -------------------------------------------------------------------
        public bool TryOpenControlPanel(out string error)
        {
            error = null;
            // SDK のバージョンによってメニューパスが異なるため複数試す。
            string[] menuCandidates =
            {
                "VRChat SDK/Show Control Panel",
                "VRChat SDK/Show Control Panel ",
            };
            foreach (string m in menuCandidates)
            {
                try
                {
                    if (EditorApplication.ExecuteMenuItem(m))
                        return true;
                }
                catch (Exception e)
                {
                    Log("メニュー '" + m + "' 実行で例外: " + e.Message);
                }
            }
            error = "VRChat SDK Control Panel を自動で開けませんでした。手動で [VRChat SDK > Show Control Panel] を開いてください。";
            return false;
        }
    }

    // #########################################################################
    //  EditorWindow 本体
    // #########################################################################
    public sealed class VRChatAccountQuickSwitcher : EditorWindow
    {
        // 探索する profile index の上限 (現実的に十分大きい値)。
        private const int MaxProbeIndices = 16;

        private VrcSdkBridge _bridge;
        private CurrentUserInfo _current;
        private List<ProfileEntry> _profiles = new List<ProfileEntry>();

        private Vector2 _scroll;
        private bool _showDiagnostics;
        private bool _showReset;
        private string _lastResultMessage;   // 直近操作の結果 (Window 内に表示)
        private MessageType _lastResultType = MessageType.Info;
        private int _manualIndex;            // 診断: 手動でテストする profile index

        // メニュー: VRChat SDK > Account Quick Switcher
        [MenuItem("VRChat SDK/Account Quick Switcher", priority = 1100)]
        public static void Open()
        {
            VRChatAccountQuickSwitcher window = GetWindow<VRChatAccountQuickSwitcher>(false, "Account Switcher", true);
            window.minSize = new Vector2(380, 460);
            window.Show();
        }

        private void OnEnable()
        {
            EnsureBridge();
            Refresh();

            // 再コンパイル後、最後に選んだ profile index を復元する試み。
            TryRestoreLastProfileIndexSilently();
        }

        private void EnsureBridge()
        {
            if (_bridge == null)
                _bridge = new VrcSdkBridge();
        }

        // -------------------------------------------------------------------
        //  再コンパイル後の復元 (静かに / 失敗しても無害)
        // -------------------------------------------------------------------
        private void TryRestoreLastProfileIndexSilently()
        {
            try
            {
                EnsureBridge();
                if (!_bridge.SdkAvailable) return;

                // 過去にこのツールで切り替えた記録が無ければ、勝手に変更しない。
                if (!ProfileLabelStore.HasLastProfileIndex()) return;

                int last = ProfileLabelStore.GetLastProfileIndex();
                int currentIdx = _bridge.GetCurrentProfileIndex();

                // 安全のため、復元するのは「明示的な別アカウント(1以上)」だけ。
                // メイン(初期)状態は再コンパイル時に自然に戻るので、こちらからは触らない。
                if (last >= 1 && last != currentIdx)
                {
                    string err;
                    if (_bridge.TrySetProfileIndex(last, out err))
                    {
                        string loadErr;
                        _bridge.TryLoadCredentials(out loadErr); // 失敗は無視
                        Refresh();
                    }
                }
            }
            catch
            {
                // 復元はベストエフォート。失敗しても何もしない。
            }
        }

        // -------------------------------------------------------------------
        //  データ更新
        // -------------------------------------------------------------------
        private void Refresh()
        {
            EnsureBridge();
            try
            {
                _current = _bridge.GetCurrentUser();

                // SecurePlayerPrefs が無い環境向け: ログイン中の表示名を
                // 現在の profile index にローカルキャッシュして「誰が居るか」を覚える。
                // (保存するのは公開表示名のみ。認証情報ではない)
                // ProfileIndex は -1(メイン) も有効なので下限チェックはしない。
                if (_current != null && _current.IsLoggedIn &&
                    !string.IsNullOrEmpty(_current.DisplayName))
                {
                    ProfileLabelStore.SetCachedName(_current.ProfileIndex, _current.DisplayName);
                }

                _profiles = _bridge.EnumerateProfiles(
                    MaxProbeIndices, _current != null ? _current.ProfileIndex : -1);
            }
            catch (Exception e)
            {
                _current = new CurrentUserInfo();
                _profiles = new List<ProfileEntry>();
                SetResult("更新中にエラーが発生しました: " + e.Message, MessageType.Error);
            }
            Repaint();
        }

        private void SetResult(string message, MessageType type)
        {
            _lastResultMessage = message;
            _lastResultType = type;
        }

        // ===================================================================
        //  GUI
        // ===================================================================
        private void OnGUI()
        {
            EnsureBridge();

            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            DrawHeader();

            if (_bridge == null || !_bridge.SdkAvailable)
            {
                DrawSdkMissing();
                DrawDiagnostics();
                EditorGUILayout.EndScrollView();
                return;
            }

            DrawCurrentAccount();
            EditorGUILayout.Space();
            DrawAccountList();
            EditorGUILayout.Space();
            DrawActions();
            EditorGUILayout.Space();
            DrawLastResult();
            EditorGUILayout.Space();
            DrawResetSection();
            EditorGUILayout.Space();
            DrawDiagnostics();

            EditorGUILayout.EndScrollView();
        }

        private void DrawHeader()
        {
            GUIStyle title = new GUIStyle(EditorStyles.boldLabel);
            title.fontSize = 16;
            EditorGUILayout.LabelField("VRChat アカウント切り替え", title);
            EditorGUILayout.LabelField("Account Quick Switcher", EditorStyles.miniLabel);
            DrawSeparator();
        }

        private void DrawSdkMissing()
        {
            EditorGUILayout.HelpBox(
                "VRChat SDK が見つかりませんでした。\n" +
                "VRChat SDK (Worlds または Avatars) をプロジェクトにインポートしてから、\n" +
                "このウィンドウの [更新 / Refresh] を押してください。\n\n" +
                "SDK が無くてもこのツールはエラーを出さずに待機します。",
                MessageType.Warning);

            if (GUILayout.Button("更新 / Refresh"))
            {
                _bridge = null; // 再検出
                Refresh();
            }
        }

        // --- 1. 現在のアカウントを大きく表示 ---
        private void DrawCurrentAccount()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            GUIStyle big = new GUIStyle(EditorStyles.boldLabel);
            big.fontSize = 13;
            EditorGUILayout.LabelField("現在のアカウント / Current Account", big);

            if (_current == null)
            {
                EditorGUILayout.LabelField("(情報を取得できませんでした)");
                EditorGUILayout.EndVertical();
                return;
            }

            string status = _current.IsLoggedIn ? "ログイン済み / Logged in" : "未ログイン / Not logged in";
            Color prev = GUI.color;
            GUI.color = _current.IsLoggedIn ? new Color(0.6f, 1f, 0.6f) : new Color(1f, 0.8f, 0.5f);
            EditorGUILayout.LabelField("状態 / Status:", status);
            GUI.color = prev;

            string display = !string.IsNullOrEmpty(_current.DisplayName) ? _current.DisplayName : "(不明 / unknown)";
            GUIStyle nameStyle = new GUIStyle(EditorStyles.boldLabel);
            nameStyle.fontSize = 15;
            EditorGUILayout.LabelField(display, nameStyle);

            if (!string.IsNullOrEmpty(_current.Username))
                EditorGUILayout.LabelField("ユーザー名 / username:", _current.Username);

            EditorGUILayout.LabelField("プロファイル番号 / profile index:",
                _bridge.DescribeProfileIndex(_current.ProfileIndex));

            string curLabel = ProfileLabelStore.GetLabel(_current.ProfileIndex);
            if (!string.IsNullOrEmpty(curLabel))
                EditorGUILayout.LabelField("ローカル表示名 / label:", curLabel);

            EditorGUILayout.EndVertical();
        }

        // --- 2. 登録済みアカウント一覧 (カード形式) ---
        private void DrawAccountList()
        {
            EditorGUILayout.LabelField("登録済みアカウント / Saved Accounts", EditorStyles.boldLabel);

            if (_profiles == null || _profiles.Count == 0)
            {
                EditorGUILayout.HelpBox(
                    "保存済みアカウントがまだ検出されていません。\n" +
                    "下の [別アカウントを追加 / Add Another Account] から追加できます。",
                    MessageType.Info);
                return;
            }

            int currentIdx = _current != null ? _current.ProfileIndex : -1;

            foreach (ProfileEntry p in _profiles)
            {
                DrawAccountCard(p, p.ProfileIndex == currentIdx);
            }
        }

        private void DrawAccountCard(ProfileEntry p, bool isActive)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.BeginHorizontal();

            // 表示名: ローカルラベル優先、無ければ humanName/キャッシュ名。
            bool isMain = p.ProfileIndex == VrcSdkBridge.DefaultProfile;
            string fallbackName = isMain ? "メインアカウント / Main" : "(名前なし / no name)";
            string shown = !string.IsNullOrEmpty(p.LocalLabel)
                ? p.LocalLabel
                : (!string.IsNullOrEmpty(p.HumanName) ? p.HumanName : fallbackName);

            GUIStyle nameStyle = new GUIStyle(EditorStyles.boldLabel);
            nameStyle.fontSize = 13;
            EditorGUILayout.LabelField((isMain ? "★ " : "") + shown, nameStyle);

            if (isActive)
            {
                Color prev = GUI.color;
                GUI.color = new Color(0.6f, 1f, 0.6f);
                GUILayout.Label("● 現在使用中 / Active", EditorStyles.boldLabel, GUILayout.Width(150));
                GUI.color = prev;
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.LabelField("プロファイル番号 / profile index:",
                _bridge.DescribeProfileIndex(p.ProfileIndex));
            if (!string.IsNullOrEmpty(p.HumanName))
                EditorGUILayout.LabelField("アカウント名 / name:", p.HumanName);
            if (!string.IsNullOrEmpty(p.LocalNote))
                EditorGUILayout.LabelField("メモ / note:", p.LocalNote);

            EditorGUILayout.BeginHorizontal();

            // 現在使用中のアカウントには Switch を出さない。
            if (!isActive)
            {
                if (GUILayout.Button("このアカウントに切り替える / Switch"))
                {
                    DoSwitch(p.ProfileIndex);
                }
            }

            if (GUILayout.Button("表示名を変更 / Rename Label", GUILayout.Width(180)))
            {
                DoRenameLabel(p.ProfileIndex);
            }

            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        // --- 3-5. アクションボタン群 ---
        private void DrawActions()
        {
            DrawSeparator();
            EditorGUILayout.LabelField("操作 / Actions", EditorStyles.boldLabel);

            // 3. 別アカウントを追加
            if (GUILayout.Button("＋ 別アカウントを追加 / Add Another Account", GUILayout.Height(30)))
            {
                DoAddAnotherAccount();
            }

            EditorGUILayout.BeginHorizontal();

            // 4. 更新
            if (GUILayout.Button("更新 / Refresh", GUILayout.Height(24)))
            {
                Refresh();
                SetResult("一覧を更新しました。", MessageType.Info);
            }

            // 5. メインアカウントに戻す (Safe Reset)
            if (GUILayout.Button("メインに戻す / Back to Main", GUILayout.Height(24)))
            {
                DoSafeReset();
            }

            EditorGUILayout.EndHorizontal();
        }

        private void DrawLastResult()
        {
            if (string.IsNullOrEmpty(_lastResultMessage))
                return;
            EditorGUILayout.HelpBox(_lastResultMessage, _lastResultType);
        }

        // --- 初期化 / リセット (折りたたみ) ---
        private void DrawResetSection()
        {
            DrawSeparator();
            _showReset = EditorGUILayout.Foldout(_showReset, "初期化 / リセット / Reset", true);
            if (!_showReset)
                return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            // (1) ローカルのツール記録だけを初期化 (SDK に無害)
            EditorGUILayout.LabelField("① ツールの記録を初期化 (安全)", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "このツールが覚えているラベル/メモ/表示名キャッシュ/最後の番号を消します。\n" +
                "SDK の保存ログインには一切触れません。",
                EditorStyles.miniLabel);
            if (GUILayout.Button("ツールの記録を全部消す / Reset tool data"))
            {
                DoClearLocalData();
            }

            EditorGUILayout.Space();

            // (2) このプロファイルのローカルラベル/メモだけ消す
            if (_bridge != null && _bridge.SdkAvailable && _current != null)
            {
                string idxText = _bridge.DescribeProfileIndex(_current.ProfileIndex);
                if (GUILayout.Button("この枠(" + idxText + ")のラベル/メモ/名前キャッシュを消す"))
                {
                    DoClearOneRecord(_current.ProfileIndex);
                }
            }

            EditorGUILayout.Space();
            DrawSeparator();

            // (3) SDK の保存ログインを消す (破壊的)
            EditorGUILayout.LabelField("② SDKの保存ログインを消す (破壊的)", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "今いるプロファイルの『SDKに保存されたログイン』を消します(ログアウト)。\n" +
                "そのアカウントは次回また 2FA 込みでログインし直す必要があります。\n" +
                "botった枠を空にして作り直したい時に使ってください。",
                EditorStyles.miniLabel);
            Color prev = GUI.backgroundColor;
            GUI.backgroundColor = new Color(1f, 0.6f, 0.6f);
            if (_bridge != null && _bridge.SdkAvailable &&
                GUILayout.Button("今のプロファイルをログアウト / Logout this profile"))
            {
                DoLogoutCurrentProfile();
            }
            GUI.backgroundColor = prev;

            EditorGUILayout.EndVertical();
        }

        // --- 6. Diagnostics ---
        private void DrawDiagnostics()
        {
            DrawSeparator();
            _showDiagnostics = EditorGUILayout.Foldout(_showDiagnostics, "診断情報 / Diagnostics", true);
            if (!_showDiagnostics)
                return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.LabelField("SDK バージョン / SDK version:",
                _bridge != null ? (_bridge.SdkVersion ?? "(unknown)") : "(bridge 未初期化)");

            EditorGUILayout.LabelField("検出された VRC.Core 型:");
            if (_bridge != null && _bridge.FoundTypes.Count > 0)
            {
                foreach (string t in _bridge.FoundTypes)
                    EditorGUILayout.LabelField("  • " + t, EditorStyles.miniLabel);
            }
            else
            {
                EditorGUILayout.LabelField("  (なし / none)", EditorStyles.miniLabel);
            }

            // --- SDK が実際に持っている API の一覧 (なぜ効かないかが分かる) ---
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("SDK API の有無 (重要):", EditorStyles.boldLabel);
            if (_bridge != null)
            {
                foreach (string line in _bridge.GetApiInventory())
                    EditorGUILayout.LabelField("  • " + line, EditorStyles.miniLabel);
            }

            // --- SDK が実際に保持している profile index (生値) ---
            EditorGUILayout.Space();
            if (_bridge != null)
            {
                EditorGUILayout.LabelField("SDK実プロファイル番号 (raw):", _bridge.GetRawIndexDisplay());
                EditorGUILayout.LabelField("直近の設定に使った手段:", _bridge.LastSetProfileMethod);
            }

            // --- 手動テスト: profile index を直接いじって挙動を確かめる ---
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("手動テスト (上級者向け):", EditorStyles.boldLabel);
            EditorGUILayout.BeginHorizontal();
            _manualIndex = EditorGUILayout.IntField("profile index", _manualIndex);
            if (_manualIndex < 0) _manualIndex = 0;
            if (GUILayout.Button("適用 Set", GUILayout.Width(70)))
            {
                string e;
                bool ok = _bridge.TrySetProfileIndex(_manualIndex, out e);
                SetResult(
                    "Set(" + _manualIndex + ") => " + (ok ? "成功" : ("失敗: " + e)) +
                    " / 手段: " + _bridge.LastSetProfileMethod +
                    " / 直後のSDK実値: " + _bridge.GetRawIndexDisplay(),
                    ok ? MessageType.Info : MessageType.Error);
                Refresh();
            }
            if (GUILayout.Button("メイン Set", GUILayout.Width(80)))
            {
                string e;
                bool ok = _bridge.TrySetProfileIndex(VrcSdkBridge.DefaultProfile, out e);
                SetResult("メイン復帰 => " + (ok ? "成功" : ("失敗: " + e)) +
                    " / 直後のSDK実値: " + _bridge.GetRawIndexDisplay(),
                    ok ? MessageType.Info : MessageType.Error);
                Refresh();
            }
            if (GUILayout.Button("読む Read", GUILayout.Width(70)))
            {
                SetResult("SDK実プロファイル番号 = " + _bridge.GetRawIndexDisplay(), MessageType.Info);
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.LabelField(
                "※ [適用Set] の後『SDK実値』が入れた数字に変わるか確認してください。\n" +
                "  [メインSet] は『未設定(初期)』状態へ戻します。",
                EditorStyles.miniLabel);

            // 取得できた profile index 一覧
            EditorGUILayout.LabelField("検出された profile index:");
            if (_profiles != null && _profiles.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                foreach (ProfileEntry p in _profiles)
                {
                    if (sb.Length > 0) sb.Append(", ");
                    sb.Append(p.ProfileIndex);
                }
                EditorGUILayout.LabelField("  " + sb, EditorStyles.miniLabel);
            }
            else
            {
                EditorGUILayout.LabelField("  (なし / none)", EditorStyles.miniLabel);
            }

            // 例外ログ
            EditorGUILayout.LabelField("例外 / exception ログ:");
            if (_bridge != null && _bridge.DiagnosticLog.Count > 0)
            {
                foreach (string line in _bridge.DiagnosticLog)
                    EditorGUILayout.LabelField("  • " + line, EditorStyles.miniLabel);
            }
            else
            {
                EditorGUILayout.LabelField("  (なし / none)", EditorStyles.miniLabel);
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("ローカル保存先 / local storage:", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(ProfileLabelStore.GetStorageDescription(), EditorStyles.miniLabel);

            EditorGUILayout.Space();
            if (_bridge == null || !_bridge.SdkAvailable)
            {
                EditorGUILayout.HelpBox(
                    "SDK が見つからない場合の対処:\n" +
                    "1. VCC (VRChat Creator Companion) でこのプロジェクトに SDK を追加。\n" +
                    "2. Unity を再起動 / 再コンパイル。\n" +
                    "3. [VRChat SDK] メニューが出ているか確認。\n" +
                    "4. それでも出なければ Refresh を押して再検出。",
                    MessageType.Info);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawSeparator()
        {
            EditorGUILayout.Space(2);
            Rect r = EditorGUILayout.GetControlRect(false, 1);
            EditorGUI.DrawRect(r, new Color(0.5f, 0.5f, 0.5f, 0.5f));
            EditorGUILayout.Space(2);
        }

        // ===================================================================
        //  操作の実体
        // ===================================================================

        // このアカウントに切り替える
        private void DoSwitch(int targetIndex)
        {
            EnsureBridge();

            string err;
            if (!_bridge.TrySetProfileIndex(targetIndex, out err))
            {
                EditorUtility.DisplayDialog("切り替え失敗 / Switch failed",
                    "アカウントの切り替えに失敗しました。\n\n理由:\n" + err, "OK");
                SetResult("切り替え失敗: " + err, MessageType.Error);
                Refresh();
                return;
            }

            string loadErr;
            bool loaded = _bridge.TryLoadCredentials(out loadErr);

            // 最後の profile index を保存 (再コンパイル後復元用)。
            ProfileLabelStore.SetLastProfileIndex(targetIndex);

            // ★重要: profile index を変えただけでは APIUser.CurrentUser は前の
            //   アカウントのまま。前ユーザーを消し、保存済み認証で取り直す。
            _bridge.TryClearCurrentUser();
            string fetchErr;
            bool fetching = _bridge.TryFetchCurrentUser(
                () => { EditorApplication.delayCall += () => { if (this) { Refresh(); } }; },
                out fetchErr);

            Refresh();

            string label = ProfileLabelStore.GetLabel(targetIndex);
            string human = _bridge.GetHumanNameForIndex(targetIndex);
            string cached = ProfileLabelStore.GetCachedName(targetIndex);
            string mainName = targetIndex == VrcSdkBridge.DefaultProfile ? "メインアカウント" : null;
            string who = !string.IsNullOrEmpty(label) ? label
                        : !string.IsNullOrEmpty(human) ? human
                        : !string.IsNullOrEmpty(cached) ? cached
                        : !string.IsNullOrEmpty(mainName) ? mainName
                        : ("profile " + targetIndex);

            string idxText = _bridge.DescribeProfileIndex(targetIndex);
            string extra = loaded ? "" : "\n\n注意: " + loadErr;
            if (!fetching)
                extra += "\n\nログイン情報の取り直しができませんでした: " + fetchErr +
                         "\nVRChat SDK Control Panel を一度開くと反映されることがあります。";
            else
                extra += "\n\n(アカウント情報を取得中です。数秒後に自動更新されます)";

            EditorUtility.DisplayDialog("切り替え完了 / Switched",
                "「" + who + "」(" + idxText + ") に切り替えました。" + extra,
                "OK");
            SetResult("「" + who + "」に切り替えました (" + idxText + ")。", MessageType.Info);
        }

        // 表示名を変更 (ローカルラベルのみ・認証情報には触れない)
        private void DoRenameLabel(int index)
        {
            string current = ProfileLabelStore.GetLabel(index) ?? "";
            // シンプルなインライン入力ダイアログを使う。
            string input = RenameLabelDialog.Show(index, current);
            if (input == null)
                return; // キャンセル

            ProfileLabelStore.SetLabel(index, input);
            Refresh();
            SetResult("profile index " + index + " の表示名を「" + input + "」に変更しました。", MessageType.Info);
        }

        // 別アカウントを追加 (ウィザード風)
        private void DoAddAnotherAccount()
        {
            EnsureBridge();

            // 現在の index を避けて空き枠を探す (上書き防止)。
            int currentIdx = _bridge.GetCurrentProfileIndex();
            int unused = _bridge.FindFirstUnusedProfileIndex(MaxProbeIndices, currentIdx);

            bool ok = EditorUtility.DisplayDialog(
                "別アカウントを追加 / Add Another Account",
                "新しい空きプロファイル (profile index " + unused + ") に切り替えます。\n\n" +
                "この後の流れ:\n" +
                "1. この操作で SDK は『未ログイン』状態になります。\n" +
                "2. VRChat SDK の Control Panel が開きます。\n" +
                "3. その Authentication タブで『別アカウント』にログインしてください\n" +
                "   (このツールはあなたの ID・パスワード・2FA を一切扱いません)。\n" +
                "4. ログインできたら、このウィンドウで [更新 / Refresh] を押すと\n" +
                "   一覧に新しいアカウントが表示されます。\n\n" +
                "続けますか？",
                "続ける / Continue", "やめる / Cancel");

            if (!ok)
                return;

            string err;
            if (!_bridge.TrySetProfileIndex(unused, out err))
            {
                EditorUtility.DisplayDialog("失敗 / Failed",
                    "空きプロファイルへの切り替えに失敗しました。\n\n理由:\n" + err, "OK");
                SetResult("別アカウント追加に失敗: " + err, MessageType.Error);
                return;
            }

            // 新しいアカウントでログインし直せるよう、メモリ上のログイン状態をクリアする。
            // (Clear が無い SDK 版では Load で代用 = 空き index を読むので未ログインになる)
            string clearErr;
            if (!_bridge.TryClearCredentials(out clearErr))
            {
                string loadErr;
                _bridge.TryLoadCredentials(out loadErr);
            }
            // 前アカウントのログイン表示が残らないよう CurrentUser も消す。
            _bridge.TryClearCurrentUser();
            ProfileLabelStore.SetLastProfileIndex(unused);

            // ★重要: profile index が SDK に本当に反映されたかを確認する。
            int nowIdx = _bridge.GetCurrentProfileIndex();
            bool stuck = nowIdx == unused;

            // Control Panel を開く。
            string cpErr;
            bool opened = _bridge.TryOpenControlPanel(out cpErr);

            Refresh();

            string guide;
            if (stuck)
            {
                // 正常: SDK もこの index になっている。
                guide =
                    "空きプロファイル (profile index " + unused + ") に切り替えました。\n\n" +
                    "次に: VRChat SDK の Authentication で『別アカウント』にログインしてください。\n" +
                    "ログイン後、このウィンドウの [更新 / Refresh] を押すと一覧に出ます。\n\n" +
                    "元のアカウントへは、いつでも [メインに戻す] かカードの [切り替える] で戻れます。";
                if (!opened)
                    guide += "\n\n（Control Panel を自動で開けませんでした: " + cpErr + "）";
                SetResult(guide, MessageType.Info);
            }
            else
            {
                // 異常: SDK 側に profile index が反映されていない。
                guide =
                    "⚠ 注意: profile index の切り替えが SDK に反映されませんでした。\n\n" +
                    "設定に使った手段: " + _bridge.LastSetProfileMethod + "\n" +
                    "現在のSDK番号: " + _bridge.DescribeProfileIndex(nowIdx) +
                    " (期待値 " + unused + ")\n\n" +
                    "この状態でのログインは控えてください。\n" +
                    "診断情報(Diagnostics)の内容を作者に共有いただければ調整します。";
                SetResult("⚠ profile index が反映されていません。手段: " +
                    _bridge.LastSetProfileMethod, MessageType.Error);
            }

            EditorUtility.DisplayDialog("別アカウントを追加 / Add Another Account", guide, "OK");
        }

        // メインアカウント (初期/未設定プロファイル) に戻す。
        private void DoSafeReset()
        {
            EnsureBridge();

            bool ok = EditorUtility.DisplayDialog(
                "メインに戻す / Back to Main",
                "最初に普通にログインした『メイン(初期)プロファイル』に戻します。\n" +
                "認証情報は削除されません。続けますか？",
                "戻す / Back", "やめる / Cancel");
            if (!ok)
                return;

            string err;
            if (!_bridge.TrySetProfileIndex(VrcSdkBridge.DefaultProfile, out err))
            {
                string detail =
                    "メインプロファイルへの復帰に失敗しました。\n\n理由:\n" + err + "\n\n" +
                    "対処案:\n" +
                    "1. Unity を再起動すると、多くの場合メイン状態に戻ります。\n" +
                    "2. VRChat SDK Control Panel を開いて、ログイン状態を確認する。\n" +
                    "3. 診断情報 (Diagnostics) の例外ログを確認する。";
                EditorUtility.DisplayDialog("失敗 / Failed", detail, "OK");
                SetResult(detail, MessageType.Error);
                Refresh();
                return;
            }

            string loadErr;
            _bridge.TryLoadCredentials(out loadErr);
            ProfileLabelStore.SetLastProfileIndex(VrcSdkBridge.DefaultProfile);

            // メインアカウントのログイン情報を取り直す。
            _bridge.TryClearCurrentUser();
            string fetchErr;
            bool fetching = _bridge.TryFetchCurrentUser(
                () => { EditorApplication.delayCall += () => { if (this) { Refresh(); } }; },
                out fetchErr);

            Refresh();

            string note = fetching
                ? "\n\n(アカウント情報を取得中です。数秒後に自動更新されます)"
                : "\n\nログイン情報の取り直しができませんでした: " + fetchErr;
            EditorUtility.DisplayDialog("完了 / Done",
                "メイン(初期)プロファイルに戻しました。" + note, "OK");
            SetResult("メイン(初期)プロファイルに戻しました。", MessageType.Info);
        }

        // ツールのローカル記録を全消去 (SDK には無害)。
        private void DoClearLocalData()
        {
            bool ok = EditorUtility.DisplayDialog(
                "ツールの記録を初期化 / Reset tool data",
                "このツールが覚えている内容を全部消します:\n" +
                "・各プロファイルのラベル / メモ\n" +
                "・ログイン中に覚えた表示名のキャッシュ\n" +
                "・最後に選んだ profile index\n\n" +
                "※ SDK の保存ログイン(アカウント)は消えません。安全です。\n\n" +
                "実行しますか？",
                "消す / Reset", "やめる / Cancel");
            if (!ok)
                return;

            ProfileLabelStore.ClearAllLocalData();
            Refresh();
            EditorUtility.DisplayDialog("完了 / Done", "ツールの記録を初期化しました。", "OK");
            SetResult("ツールのローカル記録を初期化しました (SDKには無害)。", MessageType.Info);
        }

        // 指定枠のローカル記録(ラベル/メモ/キャッシュ名)だけ消す。
        private void DoClearOneRecord(int index)
        {
            string idxText = _bridge.DescribeProfileIndex(index);
            bool ok = EditorUtility.DisplayDialog(
                "この枠の記録を消す",
                idxText + " のローカル記録(ラベル/メモ/名前キャッシュ)を消します。\n" +
                "SDK の保存ログインには触れません。続けますか？",
                "消す", "やめる / Cancel");
            if (!ok)
                return;

            ProfileLabelStore.ClearRecord(index);
            Refresh();
            SetResult(idxText + " のローカル記録を消しました。", MessageType.Info);
        }

        // 現在のプロファイルの SDK 保存ログインを消す (破壊的・ログアウト)。
        private void DoLogoutCurrentProfile()
        {
            EnsureBridge();
            string idxText = _bridge.DescribeProfileIndex(_current != null ? _current.ProfileIndex : 0);

            bool ok = EditorUtility.DisplayDialog(
                "ログアウト / Logout this profile",
                "今いるプロファイル(" + idxText + ")の『SDKに保存されたログイン』を消します。\n\n" +
                "・このアカウントは保存ログインが消え、次回 2FA 込みで\n" +
                "  ログインし直しが必要になります。\n" +
                "・このツールはアカウント情報を保存・抽出しません。\n" +
                "  SDK 公式の Clear() を呼ぶだけです。\n\n" +
                "本当に消しますか？",
                "ログアウトする / Logout", "やめる / Cancel");
            if (!ok)
                return;

            string err;
            bool done = _bridge.TryLogoutCurrentProfile(out err);

            // この枠の名前キャッシュも消す (もう居ないので)。
            if (_current != null)
                ProfileLabelStore.ClearCachedName(_current.ProfileIndex);

            Refresh();

            if (done)
            {
                EditorUtility.DisplayDialog("完了 / Done",
                    idxText + " をログアウトしました。\n" +
                    "この枠に別アカウントを入れたい場合は [別アカウントを追加] か、\n" +
                    "VRChat SDK Control Panel からログインしてください。", "OK");
                SetResult(idxText + " をログアウトしました。", MessageType.Info);
            }
            else
            {
                EditorUtility.DisplayDialog("失敗 / Failed",
                    "ログアウトに失敗しました。\n\n理由:\n" + err, "OK");
                SetResult("ログアウト失敗: " + err, MessageType.Error);
            }
        }
    }

    // #########################################################################
    //  表示名変更用の小さなモーダルウィンドウ
    //  (EditorUtility にはテキスト入力ダイアログが無いため自作)
    // #########################################################################
    internal sealed class RenameLabelDialog : EditorWindow
    {
        private string _value = "";
        private bool _done;
        private bool _canceled;

        // モーダル風に開いて結果を返す。キャンセル時は null。
        public static string Show(int profileIndex, string current)
        {
            RenameLabelDialog win = CreateInstance<RenameLabelDialog>();
            win.titleContent = new GUIContent("表示名の変更 / Rename");
            win._value = current ?? "";

            // 画面中央付近に小さく表示。
            win.position = new Rect(
                (Screen.currentResolution.width * 0.5f) - 180,
                (Screen.currentResolution.height * 0.5f) - 60,
                360, 130);

            win.ShowModalUtility(); // モーダルで開く (閉じるまでブロック)。

            if (win._canceled || !win._done)
                return null;
            return win._value;
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("このプロファイルのローカル表示名:", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("(認証情報ではありません。あなただけのメモ的な別名です)", EditorStyles.miniLabel);
            EditorGUILayout.Space();

            GUI.SetNextControlName("RenameField");
            _value = EditorGUILayout.TextField(_value);

            EditorGUILayout.Space();
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("OK"))
            {
                _done = true;
                Close();
            }
            if (GUILayout.Button("キャンセル / Cancel"))
            {
                _canceled = true;
                Close();
            }
            EditorGUILayout.EndHorizontal();

            // Enter で確定。
            if (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Return)
            {
                _done = true;
                Close();
            }
        }
    }
}

#endif // UNITY_EDITOR && !COMPILER_UDONSHARP
