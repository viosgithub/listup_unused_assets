#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Tools.UnusedAssets
{
    /// <summary>
    /// 不要アセット一覧を表示するエディタウィンドウ
    /// Build API（BuildReport）から実際にビルドで使用されたアセット一覧を取得し、
    /// Assets フォルダ配下の未使用アセット（.metaを含む）一覧を表示・コピーする。
    /// </summary>
    public class UnusedAssetsWindow : EditorWindow
    {
        private Vector2 _scrollPos;
        private string _reportText = "";
        private int _unusedCount;
        private DateTime _generatedAt;
        private string _status = "未計算";

        [MenuItem("Tools/不要アセット一覧を表示", priority = 200)]
        private static void Open()
        {
            var window = GetWindow<UnusedAssetsWindow>(utility: false, title: "不要アセット一覧");
            window.minSize = new Vector2(720, 360);
            window.Focus();
            window.GenerateReport();
        }

        [MenuItem("Tools/不要アセット一覧をクリップボードにコピー", priority = 201)]
        private static void CopyDirect()
        {
            // ウィンドウを開かずに即時計算しコピー
            var used = TryCollectUsedAssets(out var usedByBuild, out var usedSource) ? usedByBuild : new HashSet<string>();
            var (unused, report) = BuildUnusedReport(used);
            EditorGUIUtility.systemCopyBuffer = report;
            Debug.Log($"[不要アセット] {unused.Count} 件をクリップボードにコピーしました。（使用アセット取得元: {usedSource}）");
            EditorUtility.DisplayDialog("不要アセット", $"{unused.Count} 件をクリップボードにコピーしました\n（使用アセット取得元: {usedSource}）", "OK");
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("不要アセット一覧 (Assets配下)", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("ステータス", _status);
            EditorGUILayout.LabelField("生成時刻", _generatedAt == default ? "-" : _generatedAt.ToString("yyyy/MM/dd HH:mm:ss"));
            EditorGUILayout.LabelField("未使用件数", _unusedCount.ToString());
            EditorGUILayout.Space();

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("再計算", GUILayout.Width(120)))
                {
                    GenerateReport();
                }
                if (GUILayout.Button("全選択→コピー", GUILayout.Width(160)))
                {
                    EditorGUIUtility.systemCopyBuffer = _reportText;
                    ShowNotification(new GUIContent("クリップボードにコピーしました"));
                }
            }

            EditorGUILayout.Space();

            _scrollPos = EditorGUILayout.BeginScrollView(_scrollPos);
            EditorGUILayout.TextArea(_reportText, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }

        private void GenerateReport()
        {
            _status = "計算中...";
            Repaint();

            try
            {
                if (!TryCollectUsedAssets(out var usedAssets, out var sourceLabel))
                {
                    _status = "使用アセットの取得に失敗（フォールバック使用 or 空）";
                }

                var (unusedList, text) = BuildUnusedReport(usedAssets);
                _unusedCount = unusedList.Count;
                _reportText = text;
                _generatedAt = DateTime.Now;
                _status = $"完了（使用アセット取得元: {sourceLabel}）";
            }
            catch (Exception ex)
            {
                _status = "エラー";
                _reportText = "エラーが発生しました:\n" + ex;
                _unusedCount = 0;
            }

            Repaint();
        }

        /// <summary>
        /// Build API（DryRunBuild）→ BuildReport から使用アセット一覧を収集する。
        /// 取得に失敗した場合はシーン依存関係（AssetDatabase.GetDependencies）にフォールバックする。
        /// </summary>
        private static bool TryCollectUsedAssets(out HashSet<string> usedAssets, out string sourceLabel)
        {
            usedAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            sourceLabel = "";

            // 1) DryRunBuild で BuildReport を生成
            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            if (scenes.Length == 0)
            {
                EditorUtility.DisplayDialog("不要アセット", "有効なシーンがBuild Settingsに登録されていません。", "OK");
                sourceLabel = "未取得";
                return false;
            }

            try
            {
                var target = EditorUserBuildSettings.activeBuildTarget;
                var targetGroup = BuildPipeline.GetBuildTargetGroup(target);

                var outDir = "Temp/UnusedAssetsDryRun";
                if (!Directory.Exists(outDir)) Directory.CreateDirectory(outDir);

                // Unity 6000 では BuildOptions.DryRunBuild が存在しない可能性があるため、実行時に確認する
                var hasDryRun = Enum.TryParse("DryRunBuild", out BuildOptions dryRunFlag);
                if (!hasDryRun)
                {
                    // DryRun が無い環境では実ビルドを避け、依存関係のフォールバックに切り替える
                    return FallbackByDependencies(scenes, out usedAssets, out sourceLabel);
                }

                var opt = new BuildPlayerOptions
                {
                    scenes = scenes,
                    locationPathName = Path.Combine(outDir, "DummyPlayer"),
                    target = target,
                    targetGroup = targetGroup,
                    options = BuildOptions.StrictMode | dryRunFlag
                };

                var report = BuildPipeline.BuildPlayer(opt);

                // Build失敗時はフォールバック
                if (report == null || report.summary.result == BuildResult.Failed)
                {
                    return FallbackByDependencies(scenes, out usedAssets, out sourceLabel);
                }

                // BuildReport から packedAssets → contents → sourceAssetPath を reflection で抽出
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                ExtractUsedAssetsFromBuildReport(report, set);

                if (set.Count == 0)
                {
                    // 何らかの理由で取得できない場合はフォールバック
                    return FallbackByDependencies(scenes, out usedAssets, out sourceLabel);
                }

                usedAssets = set;
                sourceLabel = "BuildReport(packedAssets)";
                return true;
            }
            catch
            {
                return FallbackByDependencies(scenes, out usedAssets, out sourceLabel);
            }
        }

        /// <summary>
        /// BuildReport から reflection で使用アセットを抽出
        /// </summary>
        private static void ExtractUsedAssetsFromBuildReport(BuildReport report, HashSet<string> set)
        {
            // public APIとしては露出が限定されているため、reflectionで安全に参照する
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var reportType = report.GetType();

            // 例: report.packedAssets または GetPackedAssets()
            object packedAssetsObj = null;
            var packedProp = reportType.GetProperty("packedAssets", Flags);
            if (packedProp != null)
            {
                packedAssetsObj = packedProp.GetValue(report);
            }
            else
            {
                var getPacked = reportType.GetMethod("GetPackedAssets", Flags);
                if (getPacked != null)
                {
                    packedAssetsObj = getPacked.Invoke(report, null);
                }
            }

            if (packedAssetsObj == null) return;

            var enumerable = packedAssetsObj as System.Collections.IEnumerable;
            if (enumerable == null) return;

            foreach (var packed in enumerable)
            {
                if (packed == null) continue;
                var pType = packed.GetType();

                // contents or content などの配列を探す
                object contentsObj = null;
                var contentsField = pType.GetField("contents", Flags) ?? pType.GetField("content", Flags);
                if (contentsField != null)
                {
                    contentsObj = contentsField.GetValue(packed);
                }
                else
                {
                    var contentsProp = pType.GetProperty("contents", Flags) ?? pType.GetProperty("content", Flags);
                    if (contentsProp != null)
                    {
                        contentsObj = contentsProp.GetValue(packed);
                    }
                }

                if (contentsObj is System.Collections.IEnumerable contentsEnum)
                {
                    foreach (var item in contentsEnum)
                    {
                        if (item == null) continue;
                        var iType = item.GetType();

                        // sourceAssetPath または sourceAssetGUID から取得
                        string path = null;
                        var pathField = iType.GetField("sourceAssetPath", Flags);
                        if (pathField != null)
                        {
                            path = pathField.GetValue(item) as string;
                        }
                        else
                        {
                            var pathProp = iType.GetProperty("sourceAssetPath", Flags);
                            if (pathProp != null)
                            {
                                path = pathProp.GetValue(item) as string;
                            }
                        }

                        if (string.IsNullOrEmpty(path))
                        {
                            string guid = null;
                            var guidField = iType.GetField("sourceAssetGUID", Flags);
                            if (guidField != null)
                            {
                                guid = guidField.GetValue(item) as string;
                            }
                            else
                            {
                                var guidProp = iType.GetProperty("sourceAssetGUID", Flags);
                                if (guidProp != null)
                                {
                                    guid = guidProp.GetValue(item) as string;
                                }
                            }

                            if (!string.IsNullOrEmpty(guid))
                            {
                                var p = AssetDatabase.GUIDToAssetPath(guid);
                                if (!string.IsNullOrEmpty(p)) path = p;
                            }
                        }

                        if (!string.IsNullOrEmpty(path))
                        {
                            // Assets/ から始まるもののみ対象
                            if (path.Replace('\\', '/').StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                            {
                                set.Add(NormalizePath(path));
                            }
                        }
                    }
                }
            }
        }

        private static bool FallbackByDependencies(string[] scenes, out HashSet<string> usedAssets, out string sourceLabel)
        {
            // フォールバック：シーンの依存関係から収集（ビルド実使用とは差異がある可能性あり）
            usedAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deps = AssetDatabase.GetDependencies(scenes, true);
            foreach (var d in deps)
            {
                if (d.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    usedAssets.Add(NormalizePath(d));
                }
            }
            sourceLabel = "Dependencies(フォールバック)";
            return usedAssets.Count > 0;
        }

        private static (List<string> unused, string reportText) BuildUnusedReport(HashSet<string> usedAssets)
        {
            // 除外対象ディレクトリ（スクリプトが入るため未使用対象から除外）
            // 注意: 大文字小文字は無視し、正規化は NormalizePath で統一
            var excludePrefixes = new[]
            {
                "Assets/Scripts/",
                "Assets/Tests/"
            };

            // Assets配下の全ファイルを収集（フォルダと .meta を除く）
            var all = AssetDatabase.GetAllAssetPaths()
                .Where(p => p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                .Select(NormalizePath)
                .Where(p => !AssetDatabase.IsValidFolder(p))
                .Where(p => !p.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                // 例外: Scripts と Tests 配下は未使用一覧から除外
                .Where(p => !excludePrefixes.Any(pref => p.StartsWith(pref, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            var unused = new List<string>();
            foreach (var path in all)
            {
                if (!usedAssets.Contains(path))
                {
                    unused.Add(path);
                }
            }

            unused.Sort(StringComparer.OrdinalIgnoreCase);

            // 出力テキスト作成（.metaも併記）
            var sw = new System.Text.StringBuilder();
            sw.AppendLine("# 不要アセット一覧 (Assets配下)");
            sw.AppendLine("# 例外: Assets/Scripts と Assets/Tests 配下は一覧に含めません（スクリプト想定）");
            sw.AppendLine($"# 件数: {unused.Count}");
            sw.AppendLine($"# 生成時刻: {DateTime.Now:yyyy/MM/dd HH:mm:ss}");
            sw.AppendLine("# 備考: DryRunBuild→BuildReportから取得。失敗時は依存関係フォールバック。");
            sw.AppendLine();

            foreach (var u in unused)
            {
                sw.AppendLine(u);
                var meta = u + ".meta";
                if (File.Exists(meta))
                {
                    sw.AppendLine(meta);
                }
            }

            return (unused, sw.ToString());
        }

        private static string NormalizePath(string p)
        {
            return p.Replace('\\', '/');
        }
    }
}
#endif