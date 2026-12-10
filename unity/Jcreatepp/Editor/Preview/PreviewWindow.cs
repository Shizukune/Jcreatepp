using System;
using System.Collections.Generic;
using System.Diagnostics;
using ClusterVR.CreatorKit.Item.Implements;
using UnityEditor;
using UnityEngine;

namespace Jcreatepp.Editor.Preview
{
    /// <summary>
    /// メニュー「Jcreate++ > プレビュー」。Jcreate++ のスクリプト（.js）を、ウィンドウの中の立方体で動かして見る。
    /// シーンのオブジェクトにも Play モードにも触れない。動きの計算は Web版の 3D プレビューと同じシミュレーター。
    /// </summary>
    public sealed class PreviewWindow : EditorWindow
    {
        [SerializeField] PreviewPanel panel = new PreviewPanel();
        Vector2 scroll;

        [MenuItem("Jcreate++/プレビュー", false, 10)]
        public static void Open()
        {
            var window = GetWindow<PreviewWindow>();
            window.titleContent = new GUIContent("Jcreate++ プレビュー");
            window.minSize = new Vector2(340, 480);
            window.Show();
        }

        void OnEnable() { panel.Enable(Repaint); }
        void OnDisable() { panel.Disable(); }
        void OnBecameInvisible() { panel.Pause(); }
        void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            panel.Draw(position.width, false);
            EditorGUILayout.EndScrollView();
        }

    }

    /// <summary>Simulation and controls shared by the standalone and block-editor previews.</summary>
    [Serializable]
    public sealed class PreviewPanel
    {
        const double FrameSeconds = 1.0 / 60.0;
        /// <summary>Most simulation frames per editor update; time beyond that is dropped (no catching up).</summary>
        const int MaxFramesPerUpdate = 10;
        const long MaxMillisecondsPerUpdate = 50;
        const int LogShown = 50;

        static readonly string[] SpeedLabels = { "×0.25", "×0.5", "×1", "×2", "×4" };
        static readonly float[] Speeds = { 0.25f, 0.5f, 1f, 2f, 4f };

        static readonly Dictionary<string, string> EventLabels = new Dictionary<string, string>
        {
            { "interact", "クリックを試す" },
            { "grab", "持ったとき" },
            { "release", "離したとき" },
            { "collide", "衝突したとき" },
        };

        static readonly Dictionary<string, string> EventTips = new Dictionary<string, string>
        {
            { "interact", "クリック（使う）されたときの処理を動かします（$.onInteract）" },
            { "grab", "持たれた瞬間の処理を動かします（$.onGrab, isGrab = true）" },
            { "release", "離された瞬間の処理を動かします（$.onGrab, isGrab = false）" },
            { "collide", "何かにぶつかったときの処理を動かします（$.onCollide）。相手は仮のアイテムです" },
        };

        [SerializeField] JavaScriptAsset script;
        /// <summary>Code sent from the block editor (used when no .js is chosen); "" when none.</summary>
        [SerializeField] string blockCode = "";
        /// <summary>Why the blocks now in the editor are not what runs here (the last code that converted is); "" when they are.</summary>
        [SerializeField] string blockStale = "";
        [SerializeField] int speedIndex = 2;
        [SerializeField] bool showTransform = true;
        [SerializeField] bool showState = true;
        [SerializeField] bool showLog = true;
        bool showPreviewDetails;
        [SerializeField] bool showHelp;
        [SerializeField] string receiveName = "open";
        [SerializeField] string receiveValue = "";

        string simulatorBundle;
        SimHost host;
        PreviewStage stage;
        SimHost.Snapshot snapshot;
        readonly List<SimHost.LogLine> log = new List<SimHost.LogLine>();
        string notice = "";
        string problem = "";
        bool playing;
        double accumulated;
        double lastUpdate;
        Action repaint;
        double loopSeconds;
        double[] loopCues;
        int nextLoopCue;
        string loopMessage;

        public string Error
        {
            get { return problem != "" ? problem : snapshot != null ? snapshot.LastError : ""; }
        }

        public void PlayLoop(string code, double seconds, double[] cues, string message)
        {
            ShowCode(code, true, message);
            loopSeconds = seconds;
            loopCues = cues;
            loopMessage = message;
            nextLoopCue = 0;
        }

        public void ShowCode(string code, bool play = false, string message = null)
        {
            loopSeconds = 0;
            script = null;
            blockCode = code;
            blockStale = "";
            if (message != null)
            {
                receiveName = message;
                receiveValue = "";
            }
            Restart();
            if (play && host != null && problem == "") SetPlaying(true);
        }

        public void SyncBlockCode(string code, bool restart, string staleReason)
        {
            if (blockCode == "") return;
            blockStale = code != blockCode ? staleReason : "";
            if (blockStale != "" && code != "" && restart)
            {
                blockCode = code;
                blockStale = "";
                Restart();
            }
            if (blockStale != "") SetPlaying(false);
            if (repaint != null) repaint();
        }

        /// <summary>The script text to run: the chosen .js, else the block editor's code; null when neither.</summary>
        string Source()
        {
            if (script != null) return script.text;
            return blockCode != "" ? blockCode : null;
        }

        public void Enable(Action requestRepaint)
        {
            repaint = requestRepaint;
            stage = new PreviewStage();
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            if (Source() != null) Restart();
        }

        public void Disable()
        {
            Shutdown();
            repaint = null;
            if (stage != null)
            {
                stage.Dispose();
                stage = null;
            }
        }

        /// <summary>Stops playing and releases the script engine (closing, recompiling, entering Play mode).</summary>
        void Shutdown()
        {
            EditorApplication.update -= Tick;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= Shutdown;
            playing = false;
            if (host != null)
            {
                host.Dispose();
                host = null;
            }
        }

        /// <summary>Another tab was brought to front: the preview pauses (it does not run while not shown).</summary>
        public void Pause()
        {
            SetPlaying(false);
        }

        void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode) SetPlaying(false);
        }

        void SetPlaying(bool value)
        {
            playing = value;
            accumulated = 0;
            lastUpdate = EditorApplication.timeSinceStartup;
        }

        /// <summary>The simulator bundle shipped with this extension (Sim/jcreatepp-sim.txt).</summary>
        string LoadBundle()
        {
            if (!string.IsNullOrWhiteSpace(simulatorBundle) && simulatorBundle.Contains("var JcreateppHost;")) return simulatorBundle;
            foreach (var guid in AssetDatabase.FindAssets("jcreatepp-sim t:TextAsset"))
            {
                var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(AssetDatabase.GUIDToAssetPath(guid));
                if (asset != null && !string.IsNullOrWhiteSpace(asset.text) && asset.text.Contains("var JcreateppHost;")) return simulatorBundle = asset.text;
            }
            return null;
        }

        /// <summary>「最初から」: a new engine, the script loaded again, its 開始時 run once.</summary>
        void Restart()
        {
            SetPlaying(false);
            nextLoopCue = 0;
            if (host != null) host.Dispose();
            host = null;
            snapshot = null;
            log.Clear();
            notice = "";
            problem = "";
            var source = Source();
            if (source == null) return;

            var bundle = LoadBundle();
            if (bundle == null)
            {
                problem = "シミュレーター（jcreatepp-sim.txt）が見つかりません。Jcreatepp フォルダを丸ごと入れ直してください。";
                return;
            }
            try
            {
                host = new SimHost(bundle);
            }
            catch (Exception e)
            {
                problem = "プレビューを始められませんでした: " + e.GetType().Name + ": " + e.Message;
                return;
            }
            // The item starts at the origin, like the Web preview (the scene is not used).
            var error = host.Load(source, new double[] { 0, 0, 0 }, new double[] { 0, 0, 0, 1 });
            if (error != "")
            {
                problem = error;
                return;
            }
            notice = "開始時の処理を実行しました。▶ 再生 で毎フレームの処理が動きます。";
            Refresh();
        }

        void Tick()
        {
            if (!playing || host == null) return;
            var now = EditorApplication.timeSinceStartup;
            accumulated += Math.Min(0.25, now - lastUpdate) * Speeds[speedIndex];
            lastUpdate = now;
            var watch = Stopwatch.StartNew();
            var frames = 0;
            while (accumulated >= FrameSeconds && frames < MaxFramesPerUpdate && watch.ElapsedMilliseconds < MaxMillisecondsPerUpdate)
            {
                host.Step(FrameSeconds);
                accumulated -= FrameSeconds;
                frames++;
                if (host.IsStopped) break;
            }
            if (accumulated >= FrameSeconds) accumulated = 0; // too slow to keep up: drop the rest
            if (frames == 0) return;
            Refresh();
            if (!playing || loopSeconds <= 0 || snapshot == null) return;
            while (nextLoopCue < loopCues.Length && snapshot.Time >= loopCues[nextLoopCue])
            {
                nextLoopCue++;
                if (loopMessage != null && snapshot.Events.Contains("receive")) Fire("receive", loopMessage, "");
                else if (snapshot.Events.Contains("interact")) Fire("interact", "", "");
                if (!playing || snapshot == null) return;
            }
            if (snapshot.Time >= loopSeconds)
            {
                Restart();
                if (host != null && problem == "") SetPlaying(true);
            }
        }

        void Fire(string name, string message, string value)
        {
            if (host == null) return;
            host.Fire(name, message, value);
            Refresh();
        }

        /// <summary>Reads the simulator state after any change and redraws.</summary>
        void Refresh()
        {
            if (host == null) return;
            var next = host.TakeSnapshot();
            if (host.IsStopped)
            {
                SetPlaying(false);
                problem = host.StopReason;
            }
            if (next != null)
            {
                snapshot = next;
                log.AddRange(next.Log);
                if (log.Count > LogShown) log.RemoveRange(0, log.Count - LogShown);
            }
            if (repaint != null) repaint();
        }

        public void Draw(float width, bool embedded, bool expanded = false, bool pending = false)
        {
            var previewBlocked = embedded && (pending || blockStale != "");
            if (!embedded)
            {
                EditorGUI.BeginChangeCheck();
                script = (JavaScriptAsset)EditorGUILayout.ObjectField(new GUIContent("スクリプト"), script, typeof(JavaScriptAsset), false);
                if (EditorGUI.EndChangeCheck()) Restart();
            }
            else
            {
                EditorGUILayout.LabelField("ブロックのプレビュー", EditorStyles.boldLabel);
                if (previewBlocked)
                    EditorGUILayout.HelpBox(pending ? "ブロックを確認しています。確認後に動きを試せます。" : blockStale, MessageType.Info);
            }

            if (Source() == null)
            {
                EditorGUILayout.HelpBox("プロジェクト内の .js を選ぶとプレビューできます。", MessageType.Info);
                return;
            }

            // ② 再生
            if (!previewBlocked)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("再生", EditorStyles.boldLabel);
                Toolbar(width);
                if (embedded)
                {
                    EditorGUILayout.LabelField("イベントを起こして試す", EditorStyles.boldLabel);
                    Events();
                }
            }
            var viewportHeight = expanded ? 300f : 200f;
            var rect = GUILayoutUtility.GetRect(180f, 10000f, embedded ? viewportHeight : 220f, embedded ? viewportHeight : 320f);
            DrawViewport(rect, true);
            EditorGUILayout.LabelField("ドラッグで視点を回転 · ホイールで拡大・縮小", EditorStyles.wordWrappedMiniLabel);
            if (!embedded && notice != "") EditorGUILayout.HelpBox(notice, MessageType.None);
            if (problem != "") EditorGUILayout.HelpBox(problem, MessageType.Error);
            if (snapshot != null && snapshot.LastError != "") EditorGUILayout.HelpBox("スクリプトでエラーが起きました: " + snapshot.LastError, MessageType.Warning);

            if (!embedded)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("イベントを起こして試す", EditorStyles.boldLabel);
                Events();
            }

            EditorGUILayout.Space();
            if (embedded)
                showPreviewDetails = EditorGUILayout.Foldout(showPreviewDetails, "位置・変数・ログ", true);
            if (!embedded || showPreviewDetails)
            {
                TransformSection();
                StateSection();
                LogSection();
            }
            if (!embedded)
            {
                HelpSection();
                Footer();
            }
        }

        public void DrawViewport(Rect rect, bool interactive, bool showSendSignal = false)
        {
            if (stage == null) return;
            if (interactive && stage.HandleInput(rect) && repaint != null) repaint();
            var position = snapshot != null ? new Vector3((float)snapshot.Position[0], (float)snapshot.Position[1], (float)snapshot.Position[2]) : Vector3.zero;
            var rotation = snapshot != null
                ? new Quaternion((float)snapshot.Rotation[0], (float)snapshot.Rotation[1], (float)snapshot.Rotation[2], (float)snapshot.Rotation[3])
                : Quaternion.identity;
            stage.Draw(rect, position, rotation);
            if (!showSendSignal || Event.current.type != EventType.Repaint || snapshot == null) return;
            for (var i = log.Count - 1; i >= 0 && snapshot.Time - log[i].Time < 0.8; i--)
            {
                if (log[i].Kind != "send") continue;
                var badge = new Rect(rect.x + 6, rect.y + 6, 100, 20);
                EditorGUI.DrawRect(badge, new Color(0.12f, 0.34f, 0.24f, 0.95f));
                GUI.Label(badge, "送信を再現", EditorStyles.whiteMiniLabel);
                break;
            }
        }

        void Toolbar(float width)
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            using (new EditorGUI.DisabledScope(host == null))
            {
                var playContent = playing
                    ? new GUIContent(" 一時停止", EditorGUIUtility.IconContent("PauseButton").image, "毎フレームの処理を止めます")
                    : new GUIContent(" 再生", EditorGUIUtility.IconContent("PlayButton").image, "毎フレームの処理を動かします（$.onUpdate）");
                if (GUILayout.Button(playContent, EditorStyles.toolbarButton, GUILayout.Width(80))) SetPlaying(!playing);
                if (GUILayout.Button(new GUIContent(" 1コマ", EditorGUIUtility.IconContent("StepButton").image, "1/60 秒だけ進めます"), EditorStyles.toolbarButton, GUILayout.Width(64)))
                {
                    host.Step(FrameSeconds);
                    Refresh();
                }
            }
            if (GUILayout.Button(new GUIContent(" 最初から", EditorGUIUtility.IconContent("Refresh").image, "読み込み直して、開始時の処理からやり直します"), EditorStyles.toolbarButton, GUILayout.Width(80)))
            {
                Restart();
            }
            // In a narrow window the speed and the time go to a second toolbar row.
            if (width < 420f)
            {
                GUILayout.FlexibleSpace();
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            }
            speedIndex = EditorGUILayout.Popup(speedIndex, SpeedLabels, EditorStyles.toolbarPopup, GUILayout.Width(56));
            GUILayout.FlexibleSpace();
            GUILayout.Label(snapshot != null ? snapshot.Time.ToString("0.00") + " 秒" : "", EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();
        }

        void Events()
        {
            if (host == null || snapshot == null)
            {
                EditorGUILayout.HelpBox("スクリプトを読み込むと、ここにイベントのボタンが出ます。", MessageType.None);
                return;
            }
            var buttons = new List<string>();
            foreach (var e in snapshot.Events) if (EventLabels.ContainsKey(e)) buttons.Add(e);
            var receives = snapshot.Events.Contains("receive");
            if (buttons.Count == 0 && !receives)
            {
                EditorGUILayout.HelpBox("このスクリプトには、ボタンで起こせるイベント（インタラクト時など）がありません。▶ 再生 で毎フレームの処理を試せます。", MessageType.Info);
                return;
            }
            // Two buttons per row so long Japanese labels fit in a narrow window.
            for (var i = 0; i < buttons.Count; i += 2)
            {
                EditorGUILayout.BeginHorizontal();
                for (var j = i; j < Math.Min(i + 2, buttons.Count); j++)
                {
                    var name = buttons[j];
                    var clickAndPlay = name == "interact" && !playing;
                    var label = clickAndPlay ? "クリックして再生" : EventLabels[name];
                    var tip = clickAndPlay ? "クリックを再現して、毎フレームの動きも再生します。" : EventTips[name];
                    if (GUILayout.Button(new GUIContent(label, tip))) TryPreviewEvent(name);
                }
                EditorGUILayout.EndHorizontal();
            }
            if (receives)
            {
                EditorGUILayout.LabelField("メッセージを受け取ったとき", EditorStyles.miniBoldLabel);
                receiveName = EditorGUILayout.TextField(new GUIContent("メッセージ名", "送られてくるメッセージの名前（例: open）"), receiveName);
                receiveValue = EditorGUILayout.TextField(new GUIContent("値", "空 = 値なし／true・false = 真偽値／数字 = 数値／それ以外 = 文字"), receiveValue);
                var receiveLabel = receiveName == "open" ? "open の受信を試す" : "入力したメッセージの受信を試す";
                if (GUILayout.Button(new GUIContent(receiveLabel, "このメッセージを受け取ったことにします（$.onReceive）"))) Fire("receive", receiveName, receiveValue);
            }
        }

        void TryPreviewEvent(string name)
        {
            var start = name == "interact" && !playing;
            Fire(name, "", "");
            if (start && host != null && !host.IsStopped && problem == "") SetPlaying(true);
        }

        void TransformSection()
        {
            showTransform = EditorGUILayout.Foldout(showTransform, "位置と角度", true);
            if (!showTransform || snapshot == null) return;
            EditorGUI.indentLevel++;
            Row(new GUIContent("位置 (m)", "Position。x 右 / y 上 / z 前"), Xyz(snapshot.Position));
            Row(new GUIContent("角度 (度)", "Rotation（オイラー角）。0〜360° で表すので、何周回ったかは表せません"), Xyz(snapshot.Euler));
            EditorGUI.indentLevel--;
        }

        void StateSection()
        {
            showState = EditorGUILayout.Foldout(showState, "変数・フラグ・クールダウン", true);
            if (!showState || snapshot == null) return;
            EditorGUI.indentLevel++;
            if (snapshot.State.Count == 0)
            {
                EditorGUILayout.LabelField("まだ値の入った変数はありません。", EditorStyles.miniLabel);
            }
            else
            {
                var group = "";
                foreach (var row in snapshot.State)
                {
                    if (row.Group != group)
                    {
                        group = row.Group;
                        EditorGUILayout.LabelField(group, EditorStyles.miniBoldLabel);
                    }
                    Row(new GUIContent(row.Name), row.Text);
                }
            }
            EditorGUILayout.LabelField("値が入ったものから表示されます（一度も使われていない変数は出ません）。", EditorStyles.wordWrappedMiniLabel);
            EditorGUI.indentLevel--;
        }

        void LogSection()
        {
            showLog = EditorGUILayout.Foldout(showLog, "ログ（" + log.Count + "）", true);
            if (!showLog) return;
            EditorGUI.indentLevel++;
            if (log.Count == 0) EditorGUILayout.LabelField("まだ何も起きていません。", EditorStyles.miniLabel);
            for (var i = log.Count - 1; i >= 0; i--)
            {
                var line = log[i];
                var text = line.Time.ToString("0.00") + " 秒  " + line.Text;
                if (line.Kind == "error") EditorGUILayout.HelpBox(text, MessageType.Error);
                else EditorGUILayout.LabelField(text, EditorStyles.wordWrappedLabel);
            }
            if (log.Count > 0 && GUILayout.Button("ログを消す", EditorStyles.miniButton, GUILayout.Width(80))) log.Clear();
            EditorGUI.indentLevel--;
        }

        void HelpSection()
        {
            showHelp = EditorGUILayout.Foldout(showHelp, "動かないときは", true);
            if (!showHelp) return;
            EditorGUI.indentLevel++;
            EditorGUILayout.LabelField("・ボタンが出ないイベントは、スクリプトに入っていません（例: 「インタラクト時」のブロックが無い）。", EditorStyles.wordWrappedLabel);
            EditorGUILayout.LabelField("・メッセージは、送る側と同じ名前を「メッセージ名」に入れてください。", EditorStyles.wordWrappedLabel);
            if (snapshot != null && snapshot.Unsupported.Count > 0)
            {
                EditorGUILayout.LabelField("・プレビューで未対応の機能（何もしません）: " + string.Join(", ", snapshot.Unsupported.ToArray()), EditorStyles.wordWrappedLabel);
            }
            EditorGUI.indentLevel--;
        }

        static void Footer()
        {
            EditorGUILayout.Space();
            EditorGUILayout.HelpBox("ここでの動きは目安です。物理・ほかのアイテム・プレイヤー・音・文字の表示は再現しません（音や文字はログに出ます）。最後はワールドにアップロードして確かめてください。", MessageType.Info);
        }

        static void Row(GUIContent label, string value)
        {
            var rect = EditorGUILayout.GetControlRect();
            var valueRect = EditorGUI.PrefixLabel(rect, label);
            EditorGUI.SelectableLabel(valueRect, value);
        }

        static string Xyz(double[] v)
        {
            return v[0].ToString("0.000") + "   " + v[1].ToString("0.000") + "   " + v[2].ToString("0.000");
        }
    }
}
