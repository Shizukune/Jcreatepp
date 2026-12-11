using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using ClusterVR.CreatorKit.Item.Implements;
using Jcreatepp.Editor.Core;
using Jcreatepp.Editor.Preview;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEngine;

namespace Jcreatepp.Editor.Blocks
{
    /// <summary>
    /// メニュー「Jcreate++ > ブロックエディター」。Web 版と同じブロックを、Unity のウィンドウの中で並べて
    /// つなげ、Cluster Script を作る。ブロックの形・変換・警告・コード生成は Web 版の処理（CoreHost）がそのまま
    /// 行い、保存するファイルも Web 版と同じ形（.json）。
    /// 左: パレット（ドラッグで置く） / 中: ブロックを置く場所 / 右: 変換の結果・プレビュー・オブジェクトへの設定。
    /// </summary>
    public sealed class BlockEditorWindow : EditorWindow
    {
        const float ToolbarHeight = 21;
        const float PaletteWidth = 340;
        const float ResultWidth = 340;
        const float SnapRadius = 28;
        const float DragThreshold = 4;
        const double ConvertDelay = 0.3;
        const string SaveFolder = "Assets/Jcreatepp Scripts";
        bool quickStart;
        string introMoveId = "";
        string motionCardId = "";
        bool overlapCardVisible;
        CoreHost.AddPartResult overlapStart, overlapToggle;
        string overlapFrameId = "";
        string overlapTriggerId = "";
        const string PartsCallback = "jppOpenParts";

        static readonly Color CanvasColour = new Color(0.17f, 0.17f, 0.18f);
        static readonly Color GridColour = new Color(1, 1, 1, 0.04f);
        static readonly Color SelectColour = new Color(1f, 0.85f, 0.2f);
        static readonly Color WarnColour = new Color(1f, 0.55f, 0.1f);
        static readonly Color TargetColour = new Color(1f, 1f, 1f, 0.9f);
        static readonly string[] Axes = { "X", "Y", "Z" };

        [SerializeField] BlockEditorState state;
        /// <summary>"Assets/....json" where the blocks are saved; "" before the first save. Not undone with the blocks.</summary>
        [SerializeField] string assetPath = "";
        [SerializeField] GameObject draftTarget;
        [SerializeField] string draftPath = "";
        [SerializeField] string protectedSourcePath = "";
        [SerializeField] string savedFileText = "";
        [SerializeField] bool savedFileKnown;
        string conflictSourcePath = "";
        /// <summary>The blocks as they are in that file (state.Json's form), to tell unsaved changes even after Undo.</summary>
        [SerializeField] string savedJson = "";
        /// <summary>.js files this window wrote and the text written (same order); overwritten again without asking only while the file still has that text.</summary>
        [SerializeField] List<string> writtenPaths = new List<string>();
        [SerializeField] List<string> writtenTexts = new List<string>();
        [SerializeField] Vector2 pan = new Vector2(40, 40);
        [SerializeField] int category = 0;
        [SerializeField] GameObject editingTarget;
        [SerializeField] Vector2 paletteScroll;
        [SerializeField] Vector2 resultScroll;
        [SerializeField] Vector2 codeScroll;
        [SerializeField] string selectedId = "";
        [SerializeField] bool autoPreview = true;
        // These own live render and simulator state. Recreate them on demand after a script reload.
        [NonSerialized] PreviewPanel preview;
        [NonSerialized] PreviewPanel examplePreview;
        string examplePreviewTitle;
        string examplePreviewHint;
        Vector2 examplePreviewScroll;
        [NonSerialized] PreviewPanel inlinePreview;
        string inlinePreviewKey;
        bool expandPreview;
        Action pendingExample;
        bool hoveringExample;
        Texture2D exampleStill;
        JavaScriptAsset lastWrittenScript;
        [SerializeField] bool showCode;
        [SerializeField] bool showSetup = true;
        [SerializeField] bool showPatterns;

        CoreHost core;
        BlockCatalog catalog;
        /// <summary>Why the editor cannot be used (the core or palette did not load); "" when fine.</summary>
        string problem = "";
        /// <summary>Loading failed: not tried again until 読み込み直す (loading takes about a second).</summary>
        bool loadFailed;
        BlockWorkspace ws;
        string wsJson;
        BlockLayout layout;
        LayoutResult canvasLayout;
        Rect canvasRect, paletteRect, resultRect;
        Vector2 windowMouse;

        CoreHost.ConvertResult result;
        string resultJson;
        bool convertPending;
        double convertAt;
        readonly HashSet<string> warned = new HashSet<string>();

        // Dragging: a press on a block first waits (a click selects), then becomes a drag.
        BlockNode pending;
        Vector2 pendingAt, grabOffset;
        BlockNode dragging;
        bool dragFromPalette;
        Connection target;
        bool panning;

        readonly Dictionary<PaletteItem, BlockNode> paletteBlocks = new Dictionary<PaletteItem, BlockNode>();
        readonly Dictionary<string, BlockWorkspace> examples = new Dictionary<string, BlockWorkspace>();
        readonly List<KeyValuePair<PaletteItem, Rect>> paletteHits = new List<KeyValuePair<PaletteItem, Rect>>();
        List<CoreHost.PartInfo> parts;
        readonly Dictionary<string, Dictionary<string, string>> partValues = new Dictionary<string, Dictionary<string, string>>();
        ItemSetup.Result applyResult;
        GameObject applyTarget;
        string notice = "";

        GUIStyle blockLabel, fieldText, fieldPopup, smallWrap, categoryButton;
        readonly Dictionary<string, float> widths = new Dictionary<string, float>();
        readonly Dictionary<string, Color> colours = new Dictionary<string, Color>();

        [MenuItem("Jcreate++/ブロックエディター", false, -10)]
        public static void Open()
        {
            var window = GetWindow<BlockEditorWindow>();
            window.titleContent = new GUIContent("Jcreate++ ブロック");
            window.minSize = new Vector2(950, 420);
            window.Show();
        }

        [MenuItem("Jcreate++/選んだオブジェクトに動きを作る", false, -20)]
        public static void CreateForSelection()
        {
            var target = Selection.activeGameObject;
            if (target == null || EditorUtility.IsPersistent(target))
            {
                EditorUtility.DisplayDialog("Jcreate++", "ヒエラルキーで動きを付けたいオブジェクトを選んでください。", "OK");
                return;
            }
            OpenFor(target);
        }

        public static void OpenFor(GameObject target)
        {
            if (target == null || EditorUtility.IsPersistent(target)) return;
            Open();
            var window = GetWindow<BlockEditorWindow>();
            window.SwitchTarget(target);
        }

        bool SwitchTarget(GameObject target)
        {
            if (target != null && EditorUtility.IsPersistent(target)) return false;
            if (editingTarget == target) return true;
            if (!ConfirmDiscard()) return false;
            // Reopen the editable source for an item already made here, when available.
            var path = TargetSourceJson(target);
            // Load validates first, so a corrupt file cannot clear the previous editor or change its target.
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                if (!Load(path, false)) return false;
            }
            else Replace("", "", "");
            if (preview != null) { preview.Disable(); preview = null; }
            CloseExamplePreview();
            CloseInlinePreview();
            lastWrittenScript = null;
            editingTarget = target;
            category = 0;
            return true;
        }

        static string TargetSourceJson(GameObject target)
        {
            var item = target != null ? target.GetComponent<ScriptableItem>() : null;
            var source = item != null ? new SerializedObject(item).FindProperty("sourceCodeAsset") : null;
            var path = source != null && source.objectReferenceValue != null
                ? AssetDatabase.GetAssetPath(source.objectReferenceValue) : "";
            return string.IsNullOrEmpty(path) ? "" : Path.ChangeExtension(path, ".json").Replace('\\', '/');
        }

        void SelectEditingTarget(GameObject target)
        {
            if (editingTarget == null && target != null && !EditorUtility.IsPersistent(target) && state.Json != "")
            {
                var use = ChooseFileUse(assetPath, target);
                if (use < 0) return;
                editingTarget = target;
                if (use == 1) { draftTarget = target; draftPath = assetPath; }
                return;
            }
            SwitchTarget(target);
        }

        bool NeedsTargetCopy(GameObject target)
        {
            if (target != null && draftTarget == target && string.Equals(assetPath, draftPath, StringComparison.OrdinalIgnoreCase)) return false;
            return assetPath != "" && !string.Equals(assetPath, TargetSourceJson(target), StringComparison.OrdinalIgnoreCase);
        }

        bool IsProtectedSource(string path, bool copying)
        {
            return (copying && string.Equals(path, assetPath, StringComparison.OrdinalIgnoreCase)) ||
                (protectedSourcePath != "" && string.Equals(path, protectedSourcePath, StringComparison.OrdinalIgnoreCase));
        }

        // 0 = copy, 1 = edit the chosen file, -1 = cancel. Never guess ownership from a filename.
        int ChooseFileUse(string path, GameObject target)
        {
            if (path == "" || target == null || string.Equals(path, TargetSourceJson(target), StringComparison.OrdinalIgnoreCase)) return 1;
            var choice = EditorUtility.DisplayDialogComplex("開いたブロックの使い方",
                "「" + Path.GetFileName(path) + "」をどう使いますか？\n元の作品を残すならコピー、自分の途中保存を続けるなら直接編集を選びます。直接編集すると、このファイルを使う他のアイテムにも変更が反映されます。",
                "コピーして使う", "やめる", "このファイルを編集");
            return choice == 1 ? -1 : choice == 2 ? 1 : 0;
        }

        void RememberSavedPath(string path, bool copying, string text)
        {
            if (copying && protectedSourcePath == "") protectedSourcePath = assetPath;
            assetPath = path;
            draftPath = path;
            draftTarget = editingTarget;
            savedFileText = text;
            savedFileKnown = true;
        }

        // 0 = write, 1 = choose a new destination, -1 = cancel. Shared by draft and JS+JSON saves.
        int CheckJsonWrite(string path, string text)
        {
            if (string.Equals(path, conflictSourcePath, StringComparison.OrdinalIgnoreCase))
            {
                EditorUtility.DisplayDialog("別の名前で保存してください", "変更された元のファイルを残すため、別の保存先を選んでください。", "OK");
                return -1;
            }
            try
            {
                var full = Path.Combine(Path.GetDirectoryName(Application.dataPath), path);
                if (!File.Exists(full)) return 0;
                var current = File.ReadAllText(full, Encoding.UTF8);
                if (current == text) return 0;
                var sameFile = string.Equals(path, assetPath, StringComparison.OrdinalIgnoreCase);
                if (sameFile && savedFileKnown && current == savedFileText) return 0;
                var choice = EditorUtility.DisplayDialogComplex("編集用JSONの上書きを確認",
                    "「" + path + "」は" + (sameFile ? "開いた後に外部で変更されたか、読み込み時の内容を確認できません。" : "既に存在します。") +
                    "\n上書きすると、そのファイルにある編集内容は失われます。別名で保存すると両方を残せます。",
                    "別名で保存", "やめる", "上書きする");
                return choice == 0 ? 1 : choice == 2 ? 0 : -1;
            }
            catch (Exception e)
            {
                EditorUtility.DisplayDialog("保存先を確認できません", e.Message, "OK");
                return -1;
            }
        }

        /// <summary>Opens a saved workspace (.json) in the editor.</summary>
        public static void OpenFile(string path)
        {
            Open();
            var window = GetWindow<BlockEditorWindow>();
            if (window.ConfirmDiscard()) window.Load(path);
        }

        /// <summary>Double-clicking a Jcreate++ block file (.json) in the Project window opens it here.</summary>
        [OnOpenAsset(0)]
        static bool OnOpenAsset(int instanceId, int line)
        {
            var path = AssetDatabase.GetAssetPath(instanceId);
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return false;
            var asset = EditorUtility.InstanceIDToObject(instanceId) as TextAsset;
            if (asset == null || !asset.text.Contains("\"jcreatepp_")) return false;
            OpenFile(path);
            return true;
        }

        void OnEnable()
        {
            if (state == null)
            {
                state = CreateInstance<BlockEditorState>();
                state.hideFlags = HideFlags.HideAndDontSave;
            }
            titleContent = new GUIContent("Jcreate++ ブロック");
            // Tooltips on palette blocks need repaints while the mouse moves.
            wantsMouseMove = true;
            wantsMouseEnterLeaveWindow = true;
            Undo.undoRedoPerformed += OnUndoRedo;
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += DisposeCore;
            ws = null;
            RefreshUnsaved();
            ScheduleConvert();
        }

        void OnDisable()
        {
            if (preview != null) preview.Disable();
            preview = null;
            CloseExamplePreview();
            CloseInlinePreview();
            if (exampleStill != null) DestroyImmediate(exampleStill);
            exampleStill = null;
            Undo.undoRedoPerformed -= OnUndoRedo;
            EditorApplication.update -= Tick;
            AssemblyReloadEvents.beforeAssemblyReload -= DisposeCore;
            DisposeCore();
        }

        void OnBecameInvisible()
        {
            pendingExample = null;
            if (preview != null) preview.Pause();
            if (examplePreview != null) examplePreview.Pause();
            if (inlinePreview != null) CloseInlinePreview();
        }

        void OnDestroy()
        {
            // Unsaved blocks were asked about before closing (hasUnsavedChanges), when closing could still be cancelled.
            if (state != null) DestroyImmediate(state);
        }

        /// <summary>
        /// Unity calls this when the window (or Unity) closes with unsaved blocks and 保存 is chosen. When the blocks
        /// are not saved (the save place was not chosen), hasUnsavedChanges stays on and Unity does not close.
        /// </summary>
        public override void SaveChanges()
        {
            Save(false);
        }

        void OnLostFocus()
        {
            CancelDrag();
        }

        void DisposeCore()
        {
            if (core != null) core.Dispose();
            core = null;
        }

        // ── Core and workspace ──────────────────────────────────────────

        /// <summary>Loads the block core and the palette once (about a second); false (problem set) when it cannot.</summary>
        bool EnsureCore()
        {
            if (core != null && !core.IsStopped && catalog != null) return true;
            if (loadFailed) return false;
            if (core != null && core.IsStopped)
            {
                // The core stops itself when something went wrong inside; a new one is made and editing goes on.
                notice = core.StopReason + "（ブロック処理を読み込み直しました）";
                core.Dispose();
                core = null;
            }
            if (!LoadCore())
            {
                loadFailed = true;
                DisposeCore();
                return false;
            }
            problem = "";
            ws = null;
            return true;
        }

        bool LoadCore()
        {
            var bundle = CoreBundle.Load();
            if (bundle == null)
            {
                problem = "ブロック処理（jcreatepp-core.txt）が見つかりません。Jcreatepp フォルダを丸ごと入れ直してください。";
                return false;
            }
            try
            {
                core = new CoreHost(bundle);
            }
            catch (Exception e)
            {
                problem = e.Message + (e.InnerException != null ? "（" + e.InnerException.Message + "）" : "");
                return false;
            }
            if (core.EditorUnavailableReason != "")
            {
                problem = core.EditorUnavailableReason;
                return false;
            }
            string error;
            var loaded = BlockCatalog.Load(core, out error);
            if (loaded == null)
            {
                problem = "パレットを作れませんでした: " + error;
                return false;
            }
            catalog = loaded;
            layout = new BlockLayout(catalog, Measure);
            paletteBlocks.Clear();
            examples.Clear();
            parts = core.Parts();
            return true;
        }

        /// <summary>The workspace being edited, read again from <see cref="BlockEditorState"/> after Undo / Redo / reload.</summary>
        BlockWorkspace Workspace()
        {
            if (ws != null && wsJson == state.Json) return ws;
            try
            {
                ws = state.Json == "" ? new BlockWorkspace() : BlockWorkspace.FromJson(state.Json);
            }
            catch (FormatException e)
            {
                problem = "ブロックを読めませんでした: " + e.Message;
                ws = new BlockWorkspace();
            }
            wsJson = state.Json;
            LoadMissingShapes(ws);
            return ws;
        }

        void LoadMissingShapes(BlockWorkspace w)
        {
            if (catalog == null || core == null) return;
            var types = new List<string>();
            foreach (var b in w.All())
            {
                if (!catalog.Knows(b.Type) && !types.Contains(b.Type)) types.Add(b.Type);
            }
            string error;
            if (types.Count > 0 && !catalog.LoadShapes(core, types, out error)) problem = error;
        }

        /// <summary>Records the workspace as one Undo step and converts it again shortly.</summary>
        void Commit(string what, bool newUndoGroup = true)
        {
            ClearEventOverlap();
            if (newUndoGroup) Undo.IncrementCurrentGroup();
            Undo.RecordObject(state, "Jcreate++ ブロック: " + what);
            state.Json = ws.Tops.Count == 0 ? "" : ws.ToJson(false);
            wsJson = state.Json;
            RefreshUnsaved();
            ScheduleConvert();
            Repaint();
        }

        void OnUndoRedo()
        {
            if (state == null || state.Json == wsJson) return;
            ClearEventOverlap();
            CancelDrag();
            ws = null;
            RefreshUnsaved();
            ScheduleConvert();
            Repaint();
        }

        void ScheduleConvert()
        {
            convertPending = true;
            if (preview != null) preview.Pause();
            convertAt = EditorApplication.timeSinceStartup + ConvertDelay;
        }

        void Tick()
        {
            if (convertPending && EditorApplication.timeSinceStartup >= convertAt && dragging == null) RunConvert();
            var startExample = pendingExample;
            pendingExample = null;
            if (startExample != null && dragging == null) startExample();
        }

        /// <summary>Converts the workspace like the Web editor (errors, warnings, code, what the item needs).</summary>
        void RunConvert()
        {
            convertPending = false;
            if (!EnsureCore()) return;
            var json = state.Json == "" ? "{}" : state.Json;
            if (result != null && resultJson == json) return;
            result = core.Convert(json);
            resultJson = json;
            warned.Clear();
            foreach (var w in result.Warnings) warned.Add(w.BlockId);
            if (core.IsStopped)
            {
                notice = core.StopReason;
                resultJson = null;
            }
            SyncPreview();
            Repaint();
        }

        /// <summary>
        /// Tells an open preview of the block code about the latest conversion: it starts again with the new code
        /// (when 自動でやり直す is on), or keeps the code it has and says why that is not the blocks now.
        /// </summary>
        void SyncPreview()
        {
            if (result == null || preview == null) return;
            var code = result.Ok ? result.Code : "";
            string reason;
            if (!result.Ok) reason = "ブロックを確認してから、動きを試してください。 " + result.Error;
            else if (result.Errors.Count > 0) reason = HasMotionSuggestions()
                ? "組み方の提案や関連ブロックを確認してください。組み替えた動きをここで試せます。"
                : "「変換できないところ」のブロックを確認してから、動きを試してください。";
            else if (code == "") reason = "イベントに動作ブロックをつないでから、動きを試してください。";
            else reason = "「最新の動きを試す」を押すと、編集後の動きを確認できます。";
            preview.SyncBlockCode(code, autoPreview, reason);
        }

        bool ConvertedNow()
        {
            if (convertPending || result == null || resultJson != (state.Json == "" ? "{}" : state.Json))
            {
                resultJson = null;
                RunConvert();
            }
            return result != null;
        }

        // ── Files ───────────────────────────────────────────────────────

        string FileName
        {
            get { return assetPath != "" ? Path.GetFileName(assetPath) : "（まだ保存していません）"; }
        }

        /// <summary>
        /// Starts on other blocks (新規 / 開く). Not an Undo step: Undo would bring the old blocks back under the
        /// new file's name, so the steps before are dropped (their changes were asked about first).
        /// </summary>
        void Replace(string json, string path, string saved)
        {
            quickStart = false;
            introMoveId = "";
            ClearEventOverlap();
            Undo.ClearUndo(state);
            state.Json = json;
            assetPath = path;
            draftTarget = null;
            draftPath = "";
            protectedSourcePath = "";
            savedFileKnown = false;
            savedFileText = "";
            savedJson = saved;
            wsJson = null;
            ws = null;
            selectedId = "";
            applyResult = null;
            RefreshUnsaved();
            ScheduleConvert();
        }

        void New()
        {
            if (!ConfirmDiscard()) return;
            Replace("", "", "");
        }

        /// <summary>
        /// Blocks not in their file: changed since the last save or open (also after Undo / Redo back past a save),
        /// or never saved. Emptying a saved file counts (the file still has blocks); an empty workspace that was
        /// never saved has nothing to keep.
        /// </summary>
        bool HasUnsavedChanges()
        {
            return BlockEditorState.Unsaved(state.Json, assetPath, savedJson);
        }

        /// <summary>Tells Unity whether closing the window (or Unity) has to ask about saving first.</summary>
        void RefreshUnsaved()
        {
            if (state == null) return;
            hasUnsavedChanges = HasUnsavedChanges();
            saveChangesMessage = "Jcreate++ のブロックの変更が保存されていません（" + FileName + "）。保存しますか？";
        }

        bool ConfirmDiscard()
        {
            if (!HasUnsavedChanges()) return true;
            var choice = EditorUtility.DisplayDialogComplex("Jcreate++", "ブロックの変更が保存されていません。", "保存する", "やめる", "保存しない");
            if (choice == 1) return false;
            if (choice == 0) return Save(false);
            return true;
        }

        void PickAndLoad()
        {
            if (!ConfirmDiscard()) return;
            var start = assetPath != "" ? Path.GetDirectoryName(assetPath) : (AssetDatabase.IsValidFolder(SaveFolder) ? SaveFolder : "Assets");
            var path = EditorUtility.OpenFilePanel("Jcreate++ のブロックを開く（Web 版で保存した .json も開けます）", start, "json");
            if (string.IsNullOrEmpty(path)) return;
            Load(path);
        }

        bool Load(string path, bool chooseUse = true)
        {
            if (!EnsureCore())
            {
                EditorUtility.DisplayDialog("Jcreate++", problem, "OK");
                return false;
            }
            string text;
            try
            {
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            catch (Exception e)
            {
                EditorUtility.DisplayDialog("Jcreate++", "ファイルを読めませんでした: " + e.Message, "OK");
                return false;
            }
            BlockWorkspace loaded;
            try
            {
                loaded = BlockWorkspace.FromJson(text);
            }
            catch (FormatException e)
            {
                EditorUtility.DisplayDialog("Jcreate++", "Jcreate++ のブロックのファイルではないようです: " + e.Message, "OK");
                return false;
            }
            // The same check as the Web editor's converter (unknown blocks, size, depth).
            var check = core.Convert(text);
            if (!check.Ok)
            {
                EditorUtility.DisplayDialog("Jcreate++", "このファイルは開けません: " + check.Error, "OK");
                if (core.IsStopped) EnsureCore();
                return false;
            }
            var json = loaded.Tops.Count == 0 ? "" : loaded.ToJson(false);
            var inProject = ToAssetPath(path);
            var use = chooseUse ? ChooseFileUse(inProject ?? "", editingTarget) : 0;
            if (use < 0) return false;
            // A file outside the project is not where the blocks are saved, so they count as unsaved.
            Replace(json, inProject ?? "", inProject != null ? json : "");
            savedFileKnown = inProject != null;
            savedFileText = text;
            if (use == 1 && editingTarget != null) { draftTarget = editingTarget; draftPath = assetPath; }
            notice = inProject == null ? "プロジェクトの外のファイルを開きました。保存するときはプロジェクトの中に保存します。" : "";
            FitView();
            Repaint();
            return true;
        }

        /// <summary>Saves the blocks (.json, the Web editor's format). False when not saved.</summary>
        bool Save(bool choosePlace)
        {
            var path = assetPath;
            var usingOtherSource = editingTarget != null && NeedsTargetCopy(editingTarget);
            if (choosePlace || path == "" || usingOtherSource)
            {
                if (!AssetDatabase.IsValidFolder(SaveFolder)) AssetDatabase.CreateFolder("Assets", Path.GetFileName(SaveFolder));
                var folder = path != "" ? Path.GetDirectoryName(path) : SaveFolder;
                var name = usingOtherSource ? editingTarget.name + "_motion" :
                    path != "" ? Path.GetFileNameWithoutExtension(path) : "jcreatepp_blocks";
                foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
                path = EditorUtility.SaveFilePanelInProject("Jcreate++ のブロックを保存", name, "json",
                    "ブロックのファイル（.json）の保存先を選んでください。Web 版の「ブロックを開く」でも開けます。", folder);
                if (string.IsNullOrEmpty(path)) return false;
            }
            path = path.Replace('\\', '/');
            if (IsProtectedSource(path, usingOtherSource))
            {
                EditorUtility.DisplayDialog("別の名前で保存してください",
                    "開いた元のファイルを残すため、別の保存先を選んでください。", "OK");
                return false;
            }
            var w = Workspace();
            var text = w.ToJson(true) + "\n";
            var decision = CheckJsonWrite(path, text);
            if (decision < 0) return false;
            if (decision > 0)
            {
                conflictSourcePath = path;
                try { return Save(true); }
                finally { conflictSourcePath = ""; }
            }
            try
            {
                WriteText(path, text);
            }
            catch (Exception e)
            {
                EditorUtility.DisplayDialog("Jcreate++", "保存できませんでした: " + e.Message, "OK");
                return false;
            }
            AssetDatabase.ImportAsset(path);
            RememberSavedPath(path, usingOtherSource, text);
            savedJson = w.Tops.Count == 0 ? "" : w.ToJson(false);
            RefreshUnsaved();
            notice = "保存しました: " + path;
            Repaint();
            return true;
        }

        static void WriteText(string assetPath, string text)
        {
            var full = Path.Combine(Path.GetDirectoryName(Application.dataPath), assetPath);
            MotionFilePair.SaveJson(full, text);
        }

        /// <summary>Saves the executable JS and editable JSON together; exportOnly chooses a new destination.</summary>
        string QuickStartDestination()
        {
            if (!quickStart || assetPath != "" || editingTarget == null || TargetSourceJson(editingTarget) != "") return "";
            var name = editingTarget.name;
            foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
            name = name.Trim().TrimEnd('.');
            if (name == "") name = "新しい動き";
            var project = Path.GetDirectoryName(Application.dataPath);
            for (var index = 1; ; index++)
            {
                var stem = SaveFolder + "/" + name + "_motion" + (index == 1 ? "" : "_" + index);
                var full = Path.Combine(project, stem);
                if (!File.Exists(full + ".js") && !File.Exists(full + ".json") &&
                    !File.Exists(full + ".js.meta") && !File.Exists(full + ".json.meta") &&
                    !Directory.Exists(full + ".js") && !Directory.Exists(full + ".json"))
                    return stem + ".js";
            }
        }

        JavaScriptAsset WriteScript(bool exportOnly)
        {
            return WriteScriptWithDestination(exportOnly, false);
        }

        JavaScriptAsset WriteScriptWithDestination(bool exportOnly, bool chooseDestination)
        {
            if (!ConvertedNow() || !result.Ok || result.Code == "")
            {
                EditorUtility.DisplayDialog("Jcreate++", result != null && result.Errors.Count > 0
                    ? "ブロックにまちがいがあるので、コードを作れません。右の「変換できないところ」を直してください。"
                    : "コードを作れるブロックがありません。イベント（開始時 など）のブロックを置いて、中に動作をつなげてください。", "OK");
                return null;
            }
            string jsPath;
            var usingOtherSource = editingTarget != null && NeedsTargetCopy(editingTarget);
            var quickPath = !exportOnly && !chooseDestination ? QuickStartDestination() : "";
            if (quickPath != "")
            {
                if (!AssetDatabase.IsValidFolder(SaveFolder)) AssetDatabase.CreateFolder("Assets", Path.GetFileName(SaveFolder));
                jsPath = quickPath;
            }
            else if (assetPath == "" || exportOnly || usingOtherSource || chooseDestination)
            {
                if (!AssetDatabase.IsValidFolder(SaveFolder)) AssetDatabase.CreateFolder("Assets", Path.GetFileName(SaveFolder));
                var folder = assetPath != "" ? Path.GetDirectoryName(assetPath) : SaveFolder;
                var name = usingOtherSource && editingTarget != null ? editingTarget.name + "_motion" :
                    assetPath != "" ? Path.GetFileNameWithoutExtension(assetPath) :
                    editingTarget != null ? editingTarget.name : "新しい動き";
                foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
                jsPath = EditorUtility.SaveFilePanelInProject("動きを保存（JS と編集用データを一緒に保存します）", name, "js",
                    usingOtherSource
                        ? "「" + editingTarget.name + "」用の保存先を選びます。開いた元のファイルはそのまま残ります。"
                        : "保存先と名前を1回選ぶだけで、同名の .js と .json を作ります。", folder);
                if (string.IsNullOrEmpty(jsPath)) return null;
            }
            else
            {
                jsPath = Path.ChangeExtension(assetPath, ".js");
            }
            jsPath = jsPath.Replace('\\', '/');
            if (IsProtectedSource(Path.ChangeExtension(jsPath, ".json"), usingOtherSource))
            {
                EditorUtility.DisplayDialog("別の名前で保存してください",
                    "開いた元のファイルを残すため、別の保存先を選んでください。", "OK");
                return null;
            }
            var full = Path.Combine(Path.GetDirectoryName(Application.dataPath), jsPath);
            var wroteAt = writtenPaths.IndexOf(jsPath);
            if (File.Exists(full))
            {
                var current = File.ReadAllText(full, Encoding.UTF8);
                var changedOutside = wroteAt >= 0 && writtenTexts[wroteAt] != current;
                if (current != result.Code &&
                    !EditorUtility.DisplayDialog("JavaScript を上書き", "「" + jsPath + "」を上書きします。" +
                        (changedOutside ? "\n前回の書き出し後にファイルが変更されています。" : "") +
                        "\nこの .js を使うすべてのアイテムに反映されます。Ctrl+Z でファイルの内容は戻せません。",
                        "上書きする", "やめる"))
                {
                    return null;
                }
            }
            var jsonPath = Path.ChangeExtension(jsPath, ".json");
            var jsonText = Workspace().ToJson(true) + "\n";
            var decision = CheckJsonWrite(jsonPath, jsonText);
            if (decision < 0) return null;
            if (decision > 0)
            {
                conflictSourcePath = jsonPath;
                try { return WriteScript(true); }
                finally { conflictSourcePath = ""; }
            }
            try
            {
                var project = Path.GetDirectoryName(Application.dataPath);
                MotionFilePair.Save(Path.Combine(project, jsPath), result.Code, jsonText);
            }
            catch (Exception e)
            {
                EditorUtility.DisplayDialog("Jcreate++", "「" + jsPath + "」に書き出せませんでした: " + e.Message, "OK");
                return null;
            }
            AssetDatabase.ImportAsset(jsonPath);
            RememberSavedPath(jsonPath, usingOtherSource, jsonText);
            savedJson = Workspace().ToJson(false);
            RefreshUnsaved();
            if (wroteAt >= 0)
            {
                writtenTexts[wroteAt] = result.Code;
            }
            else
            {
                writtenPaths.Add(jsPath);
                writtenTexts.Add(result.Code);
            }
            // CCK's importer turns the .js into a JavaScriptAsset.
            AssetDatabase.ImportAsset(jsPath, ImportAssetOptions.ForceUpdate);
            var asset = AssetDatabase.LoadAssetAtPath<JavaScriptAsset>(jsPath);
            if (asset == null)
            {
                EditorUtility.DisplayDialog("Jcreate++", "「" + jsPath + "」を JavaScript Asset として読み込めませんでした。Cluster Creator Kit が入っているか確認してください。", "OK");
            }
            else
            {
                lastWrittenScript = asset;
            }
            return asset;
        }

        void ApplyToSelection(bool chooseDestination = false)
        {
            var go = editingTarget;
            if (go == null || EditorUtility.IsPersistent(go))
            {
                EditorUtility.DisplayDialog("Jcreate++", "先にヒエラルキーで、スクリプトを付けるオブジェクトを選んでください。", "OK");
                return;
            }
            if (ConvertedNow() && result.Ok && result.Code != "")
            {
                var missing = new List<string>();
                foreach (var check in SetupChecks.WorldReferenceChecks(go, ScriptAnalysis.Analyze(result.Code)))
                    if (!check.Ok) missing.Add(check.Text);
                if (missing.Count > 0 &&
                    !EditorUtility.DisplayDialog("送信先の設定を確認してください",
                        string.Join("\n", missing.ToArray()) + "\n\n設定が揃っていない送信先にはメッセージが届きません。",
                        "先に保存して設定", "戻る")) return;
            }
            var asset = WriteScriptWithDestination(false, chooseDestination);
            if (asset == null) return;
            applyResult = ItemSetup.Apply(go, asset);
            applyTarget = go;
            notice = "保存・設定できました。「" + go.name + "」に動きを付けました。シーンを Ctrl+S で保存し、Cluster へアップロードして確かめてください。アイテムへの設定は Ctrl+Z で戻せます。";
        }

        static string ToAssetPath(string fullPath)
        {
            var dataPath = Path.GetFullPath(Application.dataPath).Replace('\\', '/');
            var full = Path.GetFullPath(fullPath).Replace('\\', '/');
            if (!full.StartsWith(dataPath + "/")) return null;
            return "Assets" + full.Substring(dataPath.Length);
        }

        // ── Editing ─────────────────────────────────────────────────────

        BlockNode Selected()
        {
            return ws == null ? null : ws.Find(selectedId);
        }

        void DeleteBlock(BlockNode b, bool withBelow)
        {
            if (b == null || b.IsShadow || Workspace().Find(b.Id) != b) return;
            if (withBelow) ws.Detach(b);
            else ws.DetachHealing(b, catalog);
            ws.Relink();
            selectedId = "";
            Commit("削除");
        }

        void Duplicate(BlockNode b)
        {
            if (b == null || b.IsShadow || Workspace().Find(b.Id) != b) return;
            var box = canvasLayout != null && canvasLayout.ByNode.ContainsKey(b) ? canvasLayout.ByNode[b].Box : new Box((float)b.X, (float)b.Y, 0, 0);
            var copy = ws.Copy(b, false);
            ws.AddTop(copy, box.X + 24, box.Y + 24);
            selectedId = copy.Id;
            Commit("複製");
        }

        /// <summary>Lines the stacks up from the top left, in their current order (top to bottom).</summary>
        void CleanUp()
        {
            var tops = new List<BlockNode>(ws.Tops);
            tops.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
            double y = 20;
            foreach (var t in tops)
            {
                t.X = 20;
                t.Y = y;
                y += layout.SizeOfChain(t).H + 24;
            }
            Commit("整列");
            pan = new Vector2(20, 20);
        }

        void SetField(BlockNode b, FieldShape f, object value)
        {
            b.Fields[f.Name] = value;
            Commit("値を変える");
        }

        void Reveal(string blockId)
        {
            selectedId = blockId;
            if (canvasLayout == null) return;
            var b = ws.Find(blockId);
            BlockBox box;
            if (b == null || !canvasLayout.ByNode.TryGetValue(b, out box)) return;
            pan = new Vector2(40 - box.Box.X, 60 - box.Box.Y);
            Repaint();
        }

        void FitView()
        {
            var w = Workspace();
            if (w.Tops.Count == 0 || layout == null)
            {
                pan = new Vector2(40, 40);
                return;
            }
            var bounds = layout.Layout(w.Tops).Bounds;
            pan = new Vector2(30 - bounds.X, 30 - bounds.Y);
        }

        // ── Drawing helpers ─────────────────────────────────────────────

        void InitStyles()
        {
            if (blockLabel != null) return;
            blockLabel = new GUIStyle(EditorStyles.boldLabel) { fontSize = 11, alignment = TextAnchor.MiddleLeft, padding = new RectOffset(0, 0, 0, 0), margin = new RectOffset(0, 0, 0, 0) };
            blockLabel.normal.textColor = Color.white;
            fieldText = new GUIStyle(EditorStyles.textField) { fontSize = 11, alignment = TextAnchor.MiddleCenter, padding = new RectOffset(3, 3, 1, 1) };
            fieldText.normal.textColor = new Color(0.1f, 0.1f, 0.1f);
            fieldText.focused.textColor = new Color(0.1f, 0.1f, 0.1f);
            fieldText.normal.background = Texture2D.whiteTexture;
            fieldText.focused.background = Texture2D.whiteTexture;
            fieldPopup = new GUIStyle(EditorStyles.popup) { fontSize = 11, fixedHeight = 0 };
            smallWrap = new GUIStyle(EditorStyles.miniLabel) { wordWrap = true };
            categoryButton = new GUIStyle(EditorStyles.miniButton) { alignment = TextAnchor.MiddleLeft, padding = new RectOffset(8, 4, 0, 0) };
        }

        float Measure(string text)
        {
            InitStyles();
            float w;
            if (widths.TryGetValue(text, out w)) return w;
            w = blockLabel.CalcSize(new GUIContent(text)).x;
            widths[text] = w;
            return w;
        }

        Color ColourOf(string hex)
        {
            Color c;
            if (colours.TryGetValue(hex, out c)) return c;
            if (!ColorUtility.TryParseHtmlString(hex, out c)) c = Color.gray;
            colours[hex] = c;
            return c;
        }

        static void Fill(Rect r, Color c, float radius)
        {
            GUI.DrawTexture(r, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0, c, 0, radius);
        }

        static void Outline(Rect r, Color c, float width, float radius)
        {
            GUI.DrawTexture(r, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0, c, width, radius);
        }

        static Rect ToRect(Box b, Vector2 offset)
        {
            return new Rect(b.X + offset.x, b.Y + offset.y, b.W, b.H);
        }

        /// <summary>Draws laid-out blocks at an offset; editable fields become controls when <paramref name="interactive"/>.</summary>
        void DrawLayout(LayoutResult lr, Vector2 offset, bool interactive, bool showTemplateHints = false)
        {
            if (Event.current.type == EventType.Repaint)
            {
                foreach (var bb in lr.Blocks) DrawBlockBody(bb, offset);
                // Tabs under statement blocks go over the next block's top, so stacks look joined.
                foreach (var bb in lr.Blocks)
                {
                    if (!bb.Shape.Next) continue;
                    var b = bb.Box;
                    Fill(new Rect(b.X + offset.x + 12, b.Bottom + offset.y - 1, 16, 4), ColourOf(bb.Shape.Colour), 1);
                }
                foreach (var s in lr.Slots) Fill(ToRect(s.Box, offset), new Color(0, 0, 0, 0.35f), 6);
                foreach (var bb in lr.Blocks)
                {
                    if (bb.Block.IsShadow) continue;
                    if (interactive && bb.Block.Id == selectedId) Outline(ToRect(bb.Box, offset), SelectColour, 2, 4);
                    else if (interactive && warned.Contains(bb.Block.Id)) Outline(ToRect(bb.Box, offset), WarnColour, 2, 4);
                }
            }
            if (showTemplateHints) DrawTemplateHints(lr, offset, interactive);
            foreach (var f in lr.Fields) DrawField(f, offset, interactive);
        }

        void DrawTemplateHints(LayoutResult lr, Vector2 offset, bool interactive)
        {
            foreach (var socket in lr.Connections)
            {
                if (socket.Occupant != null) continue;
                var data = socket.Owner.Extra.String("data", "");
                var action = socket.Kind == ConnectionKind.Statement && socket.Input == "DO" &&
                    IsTemplate(data);
                var parent = socket.Owner.Parent;
                action |= socket.Kind == ConnectionKind.Next && socket.Owner.Type == "jcreatepp_start_cooldown" &&
                    parent != null && parent.Extra.String("data", "") == "jcreatepp.template.cooldown" &&
                    socket.Owner.ParentInput != null && socket.Owner.ParentInput.Name == "DO";
                var condition = socket.Kind == ConnectionKind.Value && socket.Input == "CONDITION" &&
                    data == "jcreatepp.template.condition";
                if (!action && !condition) continue;
                var hint = new Rect(socket.X + offset.x + (action ? 2 : 28), socket.Y + offset.y + 1, data == "jcreatepp.template.continuation" ? 161 : 128, 20);
                var e = Event.current;
                if (e.type == EventType.Repaint)
                {
                    Fill(hint, CanvasColour, 3);
                    Outline(hint, SelectColour, 1, 3);
                    GUI.Label(new Rect(hint.x + 4, hint.y, hint.width - 8, hint.height),
                        action ? (data == "jcreatepp.template.continuation" ? "ここに続けたい動作を置く" : "ここに動作を置く  ›") : "ここに条件を置く  ›", EditorStyles.miniLabel);
                }
                if (interactive && e.type == EventType.MouseDown && e.button == 0 &&
                    canvasRect.Contains(windowMouse) && hint.Contains(e.mousePosition))
                {
                    OpenTemplateCategory(condition ? "条件・通信" : "動作");
                    selectedId = socket.Owner.Id;
                    GUI.FocusControl(null);
                    e.Use();
                    Repaint();
                }
            }
        }

        void OpenTemplateCategory(string prefix)
        {
            var index = catalog.Categories.FindIndex(item => item.Name.StartsWith(prefix, StringComparison.Ordinal));
            if (index < 0) return;
            category = index;
            paletteScroll = Vector2.zero;
            CloseInlinePreview();
        }

        void DrawBlockBody(BlockBox bb, Vector2 offset)
        {
            var c = ColourOf(bb.Shape.Colour);
            if (bb.Block.IsShadow) c = Color.Lerp(c, Color.white, 0.25f);
            var dark = Color.Lerp(c, Color.black, 0.3f);
            var radius = bb.Shape.Output ? 8f : 3f;
            for (var i = 0; i < bb.Body.Count; i++)
            {
                var r = ToRect(bb.Body[i], offset);
                // Pieces of one block touch; a 1px overlap hides the seams.
                if (i > 0) r.yMin -= 1;
                Fill(r, c, bb.Body.Count == 1 ? radius : 2);
            }
            if (bb.Shape.IsEvent && bb.Body.Count > 0)
            {
                var top = ToRect(bb.Body[0], offset);
                Fill(new Rect(top.x, top.y, top.width, BlockLayout.HatHeight), Color.Lerp(c, Color.white, 0.2f), 6);
            }
            if (bb.Shape.Output && !bb.Block.IsShadow)
            {
                var b = bb.Box;
                Fill(new Rect(b.X + offset.x - 3, b.Y + offset.y + 5, 4, Math.Min(12, b.H - 10)), dark, 1);
            }
            if (bb.Shape.Previous && bb.Block.Parent == null)
            {
                var b = bb.Box;
                Fill(new Rect(b.X + offset.x + 12, b.Y + offset.y, 16, 3), dark, 1);
            }
            if (bb.Shape.Unknown) Outline(ToRect(bb.Box, offset), Color.red, 1, 3);
        }

        void DrawField(FieldBox f, Vector2 offset, bool interactive)
        {
            var r = ToRect(f.Box, offset);
            var field = f.Field;
            if (!field.Editable || !interactive)
            {
                if (Event.current.type != EventType.Repaint) return;
                if (field.Editable)
                {
                    if (field.Kind == "dropdown")
                    {
                        Fill(r, new Color(0, 0, 0, 0.25f), 4);
                        GUI.Label(new Rect(r.x + 5, r.y, r.width - 5, r.height), f.Text + " ▾", blockLabel);
                    }
                    else if (field.Kind == "checkbox")
                    {
                        Fill(r, Color.white, 3);
                        if (f.Text == "TRUE") GUI.Label(r, "✓", fieldText);
                    }
                    else
                    {
                        Fill(r, Color.white, 4);
                        var dark = new GUIStyle(blockLabel) { alignment = TextAnchor.MiddleCenter };
                        dark.normal.textColor = new Color(0.1f, 0.1f, 0.1f);
                        GUI.Label(r, f.Text, dark);
                    }
                }
                else
                {
                    GUI.Label(r, f.Text, blockLabel);
                }
                return;
            }
            var b = f.Block;
            switch (field.Kind)
            {
                case "text":
                {
                    var value = EditorGUI.DelayedTextField(r, f.Text, fieldText);
                    if (value != f.Text) SetField(b, field, value);
                    break;
                }
                case "number":
                {
                    var text = EditorGUI.DelayedTextField(r, f.Text, fieldText);
                    if (text != f.Text)
                    {
                        double d;
                        if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) SetField(b, field, ClampNumber(field, d));
                    }
                    break;
                }
                case "dropdown":
                {
                    var labels = new string[field.Options.Count];
                    var current = b.Fields.Has(field.Name) ? b.Fields[field.Name] as string : field.Value as string;
                    var index = 0;
                    for (var i = 0; i < labels.Length; i++)
                    {
                        labels[i] = field.Options[i][0];
                        if (field.Options[i][1] == current) index = i;
                    }
                    var chosen = EditorGUI.Popup(r, index, labels, fieldPopup);
                    if (chosen != index && chosen >= 0 && chosen < labels.Length) SetField(b, field, field.Options[chosen][1]);
                    break;
                }
                case "checkbox":
                {
                    var on = f.Text == "TRUE";
                    var now = EditorGUI.Toggle(r, on);
                    if (now != on) SetField(b, field, now ? "TRUE" : "FALSE");
                    break;
                }
            }
        }

        /// <summary>Like Blockly's number field: inside min / max, rounded to the precision.</summary>
        static double ClampNumber(FieldShape f, double d)
        {
            if (f.Precision.HasValue && f.Precision.Value > 0)
            {
                d = Math.Round(d / f.Precision.Value) * f.Precision.Value;
                var digits = f.Precision.Value.ToString("R", CultureInfo.InvariantCulture);
                var dot = digits.IndexOf('.');
                if (dot >= 0) d = Math.Round(d, Math.Min(15, digits.Length - dot - 1));
            }
            if (f.Min.HasValue) d = Math.Max(f.Min.Value, d);
            if (f.Max.HasValue) d = Math.Min(f.Max.Value, d);
            return d;
        }

        // ── OnGUI ───────────────────────────────────────────────────────

        void OnGUI()
        {
            InitStyles();
            var e = Event.current;
            var mouseMoved = e.type == EventType.MouseMove;
            if (mouseMoved)
            {
                pendingExample = null;
                hoveringExample = false;
            }
            if (e.type == EventType.MouseLeaveWindow) CloseInlinePreview();
            windowMouse = e.mousePosition;
            var resultW = position.width < 1000 ? 280 : ResultWidth;
            var paletteW = Math.Min(PaletteWidth, Math.Max(250f, position.width - resultW - 290f));
            if (expandPreview && (preview != null || examplePreview != null))
                resultW = Math.Max(resultW, Math.Min(position.width * 0.5f, position.width - paletteW - 200f));
            paletteRect = new Rect(0, ToolbarHeight, paletteW, position.height - ToolbarHeight);
            resultRect = new Rect(position.width - resultW, ToolbarHeight, resultW, position.height - ToolbarHeight);
            canvasRect = new Rect(paletteW, ToolbarHeight, position.width - paletteW - resultW, position.height - ToolbarHeight);

            DrawToolbar();
            if (!EnsureCore())
            {
                GUILayout.BeginArea(new Rect(10, ToolbarHeight + 10, position.width - 20, position.height - ToolbarHeight - 20));
                EditorGUILayout.HelpBox(problem, MessageType.Error);
                if (GUILayout.Button("読み込み直す", GUILayout.Width(120)))
                {
                    problem = "";
                    loadFailed = false;
                    DisposeCore();
                }
                GUILayout.EndArea();
                return;
            }
            Workspace();
            HandleDrag(e);
            // A cancelled drag reads the workspace back from the state.
            Workspace();
            canvasLayout = layout.Layout(ws.Tops);
            DrawCanvas(e);
            DrawPalette(e);
            if (mouseMoved && !hoveringExample && inlinePreview != null)
            {
                CloseInlinePreview();
                Repaint();
            }
            DrawResults();
            DrawDragged();
            HandleKeys(e);
        }

        void DrawToolbar()
        {
            GUILayout.BeginArea(new Rect(0, 0, position.width, ToolbarHeight));
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            if (GUILayout.Button("新規", EditorStyles.toolbarButton, GUILayout.Width(44))) New();
            if (GUILayout.Button(new GUIContent("開く...", "保存したブロック（.json）を開きます。Web 版で保存したファイルも開けます"), EditorStyles.toolbarButton, GUILayout.Width(52)))
            {
                PickAndLoad();
                GUIUtility.ExitGUI();
            }
            if (GUILayout.Button(new GUIContent("途中保存", "作りかけのブロックを保存します（未完成でも保存できます）"), EditorStyles.toolbarButton, GUILayout.Width(80)))
            {
                Save(false);
                GUIUtility.ExitGUI();
            }
            if (GUILayout.Button("途中のブロックを別名で保存...", EditorStyles.toolbarButton, GUILayout.Width(165)))
            {
                Save(true);
                GUIUtility.ExitGUI();
            }
            GUILayout.Space(8);
            using (new EditorGUI.DisabledScope(ws == null || ws.Tops.Count == 0))
            {
                if (GUILayout.Button(new GUIContent("整列", "ブロックのかたまりを左上から縦に並べます"), EditorStyles.toolbarButton, GUILayout.Width(44))) CleanUp();
                if (GUILayout.Button(new GUIContent("全体を表示", "ブロックが見える位置に移動します"), EditorStyles.toolbarButton, GUILayout.Width(72))) FitView();
            }
            GUILayout.FlexibleSpace();
            GUILayout.Label(FileName + (HasUnsavedChanges() ? " *" : ""), EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();
            GUILayout.EndArea();
        }

        void DrawCanvas(Event e)
        {
            GUI.BeginGroup(canvasRect);
            var local = new Rect(0, 0, canvasRect.width, canvasRect.height);
            if (e.type == EventType.Repaint)
            {
                EditorGUI.DrawRect(local, CanvasColour);
                const float grid = 24;
                for (var x = Mathf.Repeat(pan.x, grid); x < local.width; x += grid) EditorGUI.DrawRect(new Rect(x, 0, 1, local.height), GridColour);
                for (var y = Mathf.Repeat(pan.y, grid); y < local.height; y += grid) EditorGUI.DrawRect(new Rect(0, y, local.width, 1), GridColour);
            }
            if (ws.Tops.Count == 0 && dragging == null && e.type == EventType.Repaint)
            {
                var hint = new GUIStyle(EditorStyles.centeredGreyMiniLabel) { fontSize = 12, wordWrap = true };
                GUI.Label(new Rect(20, local.height / 2 - 40, local.width - 40, 80),
                    "左のパレットからブロックをドラッグして、ここに置きます。\nまず「イベント」の「開始時」などを置いて、その中に動作のブロックをつなげます。", hint);
            }
            DrawLayout(canvasLayout, pan, dragging == null, true);
            overlapCardVisible = false;
            motionCardId = "";
            if (dragging == null) DrawMotionCard(local);

            if (dragging != null && target != null && e.type == EventType.Repaint) DrawTarget(target);

            // Presses the field controls did not take.
            if (e.type == EventType.MouseDown && local.Contains(e.mousePosition) && dragging == null)
            {
                var p = e.mousePosition - pan;
                var hit = canvasLayout.HitBlock(p.x, p.y);
                var block = hit == null ? null : hit.Block;
                while (block != null && block.IsShadow) block = block.Parent;
                if (e.button == 0 && block != null)
                {
                    var box = canvasLayout.ByNode[block].Box;
                    pending = block;
                    pendingAt = windowMouse;
                    grabOffset = new Vector2(box.X + pan.x + canvasRect.x, box.Y + pan.y + canvasRect.y) - windowMouse;
                    selectedId = block.Id;
                    GUI.FocusControl(null);
                    GUIUtility.keyboardControl = 0;
                    e.Use();
                }
                else if (e.button == 1 && block != null)
                {
                    selectedId = block.Id;
                    ContextMenu(block);
                    e.Use();
                }
                else if (e.button == 0 || e.button == 2)
                {
                    selectedId = "";
                    GUI.FocusControl(null);
                    panning = true;
                    e.Use();
                }
            }
            if (e.type == EventType.ScrollWheel && local.Contains(e.mousePosition))
            {
                pan -= (e.shift ? new Vector2(e.delta.y, 0) : e.delta) * 12;
                e.Use();
            }
            GUI.EndGroup();
        }

        void DrawTarget(Connection c)
        {
            var p = new Vector2(c.X, c.Y) + pan;
            switch (c.Kind)
            {
                case ConnectionKind.Value:
                {
                    var size = c.Occupant != null ? layout.SizeOf(c.Occupant) : new Box(0, 0, BlockLayout.EmptySlotWidth, BlockLayout.FieldHeight);
                    var shown = c.Occupant ?? ShownIn(c);
                    if (shown != null) size = layout.SizeOf(shown);
                    Outline(new Rect(p.x - 2, p.y - 2, size.W + 4, size.H + 4), TargetColour, 2, 6);
                    break;
                }
                default:
                    Fill(new Rect(p.x, p.y - 2, 70, 4), TargetColour, 2);
                    break;
            }
        }

        static BlockNode ShownIn(Connection c)
        {
            var slot = c.Owner.Slot(c.Input);
            return slot == null ? null : slot.Shown;
        }

        void ContextMenu(BlockNode b)
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("複製"), false, () => Duplicate(b));
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("削除（下のブロックはつなげたまま）"), false, () => DeleteBlock(b, false));
            menu.AddItem(new GUIContent("ここから下をまとめて削除"), false, () => DeleteBlock(b, true));
            var shape = catalog.Get(b.Type);
            if (shape.Tooltip != "")
            {
                menu.AddSeparator("");
                menu.AddDisabledItem(new GUIContent(shape.Tooltip.Replace("/", "／")));
            }
            menu.ShowAsContext();
        }

        void HandleKeys(Event e)
        {
            if ((e.type == EventType.ValidateCommand || e.type == EventType.ExecuteCommand) && GUIUtility.keyboardControl == 0)
            {
                var b = Selected();
                if (b == null) return;
                var name = e.commandName;
                if (name == "Delete" || name == "SoftDelete" || name == "Duplicate")
                {
                    if (e.type == EventType.ExecuteCommand)
                    {
                        if (name == "Duplicate") Duplicate(b);
                        else DeleteBlock(b, false);
                    }
                    e.Use();
                }
            }
            else if (e.type == EventType.KeyDown && GUIUtility.keyboardControl == 0 && (e.keyCode == KeyCode.Delete || e.keyCode == KeyCode.Backspace))
            {
                var b = Selected();
                if (b != null)
                {
                    DeleteBlock(b, false);
                    e.Use();
                }
            }
        }

        // ── Dragging ────────────────────────────────────────────────────

        void HandleDrag(Event e)
        {
            if (pending == null && dragging == null && !panning) return;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
            {
                CancelDrag();
                e.Use();
                return;
            }
            if (e.type == EventType.MouseDrag)
            {
                if (panning)
                {
                    pan += e.delta;
                }
                else if (pending != null && (windowMouse - pendingAt).magnitude > DragThreshold)
                {
                    ClearEventOverlap();
                    ws.Detach(pending);
                    dragging = pending;
                    dragFromPalette = false;
                    pending = null;
                }
                if (dragging != null) UpdateTarget();
                e.Use();
                Repaint();
            }
            else if (e.rawType == EventType.MouseUp)
            {
                if (dragging != null) Drop();
                pending = null;
                panning = false;
                e.Use();
                Repaint();
            }
        }

        /// <summary>Where the dragged chain's top-left is on the canvas.</summary>
        Vector2 DropPoint()
        {
            return windowMouse + grabOffset - canvasRect.position - pan;
        }

        void UpdateTarget()
        {
            target = null;
            if (!canvasRect.Contains(windowMouse)) return;
            var p = DropPoint();
            var chain = layout.SizeOfChain(dragging);
            target = canvasLayout.FindTarget(catalog.Get(dragging.Type), catalog.Get(dragging.Last.Type), p.x, p.y, chain.H, catalog, SnapRadius);
        }

        void Drop()
        {
            UpdateTarget();
            var b = dragging;
            var fromPalette = dragFromPalette;
            var p = DropPoint();
            var t = target;
            dragging = null;
            target = null;
            if (paletteRect.Contains(windowMouse))
            {
                // Dropped back on the palette: deleted (from the palette: nothing happens).
                if (!fromPalette) Commit("削除");
                selectedId = "";
                return;
            }
            if (!canvasRect.Contains(windowMouse))
            {
                if (!fromPalette) ws = null; // back where it was
                return;
            }
            var bump = new Vector2(p.x + 30, p.y + 30);
            var overlapClick = t == null ? OverlappedClick(b, p) : "";
            if (t == null) ws.AddTop(b, Snap(p.x), Snap(p.y));
            else
            {
                switch (t.Kind)
                {
                    case ConnectionKind.Value:
                        ws.ConnectValue(t.Owner, t.Input, b, bump.x, bump.y);
                        break;
                    case ConnectionKind.Next:
                        ws.ConnectStatement(t.Owner, null, b, catalog, bump.x, bump.y);
                        break;
                    case ConnectionKind.Statement:
                        ws.ConnectStatement(t.Owner, t.Input, b, catalog, bump.x, bump.y);
                        break;
                    case ConnectionKind.Above:
                        ws.ConnectAbove(t.Owner, b, t.Owner.X, t.Owner.Y - layout.SizeOfChain(b).H);
                        break;
                }
            }
            selectedId = b.Id;
            Commit(fromPalette ? "追加" : "移動");
            if (overlapClick != "")
            {
                overlapFrameId = b.Id;
                overlapTriggerId = overlapClick;
                overlapStart = core.RepairMotion(state.Json, b.Id, "start", overlapClick);
                overlapToggle = core.RepairMotion(state.Json, b.Id, "toggle", overlapClick);
            }
        }

        void ClearEventOverlap()
        {
            overlapFrameId = "";
            overlapTriggerId = "";
            overlapStart = overlapToggle = null;
        }

        string OverlappedClick(BlockNode frame, Vector2 at)
        {
            if (frame.Type != "jcreatepp_on_update" || frame.Extra.Bool("collapsed", false) ||
                !frame.Extra.Bool("enabled", true)) return "";
            var disabled = frame.Extra.Array("disabledReasons");
            if (disabled != null && disabled.Count > 0) return "";
            var frameLayout = layout.Layout(new[] { frame });
            var mouth = frameLayout.StatementMouths.Find(slot => slot.Owner == frame && slot.Input.Name == "DO");
            if (mouth == null) return "";
            var frameBox = frameLayout.ByNode[frame].Box;
            var header = new Box(at.x, at.y, frameBox.W, mouth.Box.Y - frameBox.Y);
            string hit = "";
            foreach (var slot in canvasLayout.StatementMouths)
            {
                if (!IsMotionTrigger(slot.Owner.Type) || slot.Owner.Parent != null ||
                    slot.Owner.Extra.Bool("collapsed", false) || slot.Input.Name != "DO" ||
                    !HeaderInMouth(header, slot.Box)) continue;
                var clickDisabled = slot.Owner.Extra.Array("disabledReasons");
                if (!slot.Owner.Extra.Bool("enabled", true) || (clickDisabled != null && clickDisabled.Count > 0)) continue;
                if (hit != "") return "";
                hit = slot.Owner.Id;
            }
            return hit;
        }

        static bool IsMotionTrigger(string type)
        {
            return type == "jcreatepp_on_interact" || type == "jcreatepp_on_receive" ||
                type == "jcreatepp_on_collide" || type == "jcreatepp_on_grab_start" ||
                type == "jcreatepp_on_grab_end" || type == "jcreatepp_on_start";
        }

        internal static bool HeaderInMouth(Box header, Box mouth)
        {
            var leadRight = Math.Min(header.Right, header.X + 72);
            var width = Math.Min(leadRight, mouth.Right) - Math.Max(header.X, mouth.X);
            var height = Math.Min(header.Bottom, mouth.Bottom) - Math.Max(header.Y, mouth.Y);
            if (width < 6 || height < 4) return false;
            const float tolerance = 4;
            var paddedWidth = Math.Min(leadRight, mouth.Right + tolerance) - Math.Max(header.X, mouth.X - tolerance);
            var paddedHeight = Math.Min(header.Bottom, mouth.Bottom + tolerance) - Math.Max(header.Y, mouth.Y - tolerance);
            return paddedWidth * paddedHeight >= 64;
        }

        static double Snap(float v)
        {
            return Math.Round(v);
        }

        void CancelDrag()
        {
            if (dragging != null && !dragFromPalette) ws = null; // read back from the state: the block returns
            dragging = null;
            pending = null;
            panning = false;
            target = null;
        }

        void DrawDragged()
        {
            if (dragging == null) return;
            var at = windowMouse + grabOffset;
            var lr = layout.LayoutAt(dragging, 0, 0);
            var shadow = new Rect(at.x + 4, at.y + 4, lr.Bounds.W, lr.Bounds.H);
            if (Event.current.type == EventType.Repaint) Fill(shadow, new Color(0, 0, 0, 0.3f), 4);
            DrawLayout(lr, at, false);
            if (paletteRect.Contains(windowMouse) && Event.current.type == EventType.Repaint && !dragFromPalette)
            {
                GUI.Label(new Rect(at.x, at.y - 18, 200, 16), "ここで離すと削除", EditorStyles.whiteBoldLabel);
            }
        }

        // ── Palette ─────────────────────────────────────────────────────

        void DrawPalette(Event e)
        {
            GUILayout.BeginArea(paletteRect, EditorStyles.helpBox);
            var names = new GUIContent[catalog.Categories.Count];
            for (var i = 0; i < names.Length; i++) names[i] = new GUIContent(i == 0 ? "テンプレート｜まずここから" : catalog.Categories[i].Name);
            category = Mathf.Clamp(category, 0, Math.Max(0, names.Length - 1));
            for (var i = 0; i < names.Length; i++)
            {
                var r = GUILayoutUtility.GetRect(names[i], EditorStyles.miniButton, GUILayout.Height(18));
                var c = ColourOf(catalog.Categories[i].Colour);
                if (e.type == EventType.Repaint) EditorGUI.DrawRect(new Rect(r.x, r.y + 2, 6, r.height - 4), c);
                var label = new Rect(r.x + 10, r.y, r.width - 10, r.height);
                if (GUI.Toggle(label, category == i, names[i], categoryButton) && category != i)
                {
                    category = i;
                    paletteScroll = Vector2.zero;
                    CloseInlinePreview();
                }
            }
            GUILayout.Space(4);
            paletteScroll = GUILayout.BeginScrollView(paletteScroll);
            paletteHits.Clear();
            if (names.Length > 0)
            {
                foreach (var item in catalog.Categories[category].Items) DrawPaletteItem(item);
            }
            // A press on a palette block starts dragging a new copy of it.
            if (e.type == EventType.MouseDown && e.button == 0 && dragging == null)
            {
                foreach (var hit in paletteHits)
                {
                    if (!hit.Value.Contains(e.mousePosition)) continue;
                    var lr = layout.LayoutAt(paletteBlocks[hit.Key], hit.Value.x, hit.Value.y);
                    if (lr.HitBlock(e.mousePosition.x, e.mousePosition.y) == null) continue;
                    dragging = ws.FromTemplate(hit.Key.Template);
                    dragFromPalette = true;
                    grabOffset = new Vector2(hit.Value.x, hit.Value.y) - e.mousePosition;
                    target = null;
                    GUI.FocusControl(null);
                    e.Use();
                    break;
                }
            }
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        void DrawPaletteItem(PaletteItem item)
        {
            switch (item.Kind)
            {
                case "label":
                    if (category != 0) GUILayout.Label(item.Text, smallWrap, GUILayout.Width(paletteRect.width - 30));
                    break;
                case "button":
                    if (item.CallbackKey == PartsCallback) DrawParts();
                    break;
                case "block":
                {
                    BlockNode node;
                    if (!paletteBlocks.TryGetValue(item, out node))
                    {
                        node = new BlockWorkspace().FromTemplate(item.Template);
                        paletteBlocks[item] = node;
                    }
                    var lr = layout.LayoutAt(node, 0, 0);
                    var r = GUILayoutUtility.GetRect(lr.Bounds.W + 12, lr.Bounds.H + 10);
                    var at = new Vector2(r.x + 6, r.y + 4);
                    DrawLayout(lr, at, false);
                    var shape = catalog.Get(item.Type);
                    if (shape.Tooltip != "") GUI.Label(new Rect(at.x, at.y, lr.Bounds.W, lr.Bounds.H), new GUIContent("", shape.Tooltip));
                    paletteHits.Add(new KeyValuePair<PaletteItem, Rect>(item, new Rect(at.x, at.y, lr.Bounds.W, lr.Bounds.H)));
                    break;
                }
            }
        }

        /// <summary>Parts (部品): a finished set of blocks added with chosen values, like the Web editor's parts tab.</summary>
        void DrawParts()
        {
            EditorGUILayout.BeginVertical(GUILayout.Width(paletteRect.width - 30));
            DrawPartsContent();
            EditorGUILayout.EndVertical();
        }

        void DrawPartsContent()
        {
            GUILayout.Label("まずは見本を選んでみよう", EditorStyles.boldLabel);
            GUILayout.Label("ブロック見本にマウスを乗せると、その下で動きが繰り返し再生されます。", smallWrap);
            GUILayout.Label("ブロックの組み方を覚えていなくても、追加して数字を変えるだけで試せます。追加したブロックは中央で大きく見られます。", smallWrap);
            DrawReadyCard("クリックで上に動く", "押すたびに1m上がります。高さは y の数字で変更できます。", TemplateKind.Interact);
            DrawReadyCard("押すと回転、もう一度で停止", "インタラクト時で開始・停止、毎フレームで回転します。", TemplateKind.Toggle);
            DrawReadyCard("上がってから元に戻る", "1秒かけて上がり、終わってから1秒かけて下がります。", TemplateKind.Sequence);
            DrawReadyCard("3秒待たないと押せないボタン", "クリックで1m上がり、次に押せるまで3秒待ちます。", TemplateKind.Cooldown);
            DrawReadyCard("押したら合図を送る", "押すと指定した相手に " + DefaultTemplateMessage + " を送ります。", TemplateKind.Send);
            DrawReadyCard("合図を受けたら上に動く", DefaultTemplateMessage + " を受けると1m上がります。送る側とメッセージ名を合わせます。", TemplateKind.Receive);
            GUILayout.Space(8);
            showPatterns = EditorGUILayout.Foldout(showPatterns, "自分で組むためのひな形", true);
            if (showPatterns)
            {
                GUILayout.Label("きっかけや条件を選び、空欄に自分の動作を置きます。", smallWrap);
                DrawTemplateButton("押したら実行", "押したときに、中の動作を一度実行します。", TemplateKind.Interact);
                DrawTemplateButton("押して開始・停止", "押すたびに、続ける動作をオン・オフします。", TemplateKind.Toggle);
                DrawTemplateButton("順番に実行", "押したら始まり、移動などの完了を待って次へ進みます。", TemplateKind.Sequence);
                DrawTemplateButton("条件に合うときだけ実行", "押したときに条件を確認し、合えば動きます。", TemplateKind.Conditional);
                DrawTemplateButton("押したあと、しばらく押せない", "押したあと、次に押せるまで初期設定で3秒待ちます。", TemplateKind.Cooldown);
                DrawTemplateButton("合図が届いたら実行", "同じ名前のメッセージが届いたときに動きます。", TemplateKind.Receive);
            }
            GUILayout.Space(8);
            GUILayout.Label("ほかの動きの見本", EditorStyles.boldLabel);
            if (parts == null || parts.Count == 0)
            {
                EditorGUILayout.HelpBox("部品を読み込めませんでした。", MessageType.Warning);
                return;
            }
            foreach (var part in parts)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                GUILayout.Label(part.Label, EditorStyles.boldLabel);
                GUILayout.Label(part.Description, smallWrap);
                Dictionary<string, string> values;
                if (!partValues.TryGetValue(part.Id, out values))
                {
                    values = new Dictionary<string, string>();
                    foreach (var p in part.Params) values[p.Key] = p.Default;
                    partValues[part.Id] = values;
                }
                foreach (var p in part.Params)
                {
                    if (p.Kind == "axis")
                    {
                        var index = Math.Max(0, Array.IndexOf(Axes, values[p.Key]));
                        values[p.Key] = Axes[EditorGUILayout.Popup(p.Label, index, Axes)];
                    }
                    else
                    {
                        double d;
                        double.TryParse(values[p.Key], NumberStyles.Float, CultureInfo.InvariantCulture, out d);
                        var now = EditorGUILayout.DoubleField(p.Label, d);
                        now = Math.Max(p.Min, Math.Min(p.Max, now));
                        values[p.Key] = now.ToString("R", CultureInfo.InvariantCulture);
                    }
                }
                var sampleKey = "part:" + part.Id;
                if (!examples.ContainsKey(sampleKey))
                {
                    var sample = core.AddPart("{}", part.Id, "{}");
                    if (sample.Ok) examples[sampleKey] = BlockWorkspace.FromJson(sample.Json);
                }
                if (DrawExample(sampleKey)) QueueExample(sampleKey, () => ShowPartPreview(part, null));
                GUILayout.Label("マウスを乗せると初期値の動きを再生します。", smallWrap);
                if (GUILayout.Button("この設定で試す ▶"))
                {
                    ShowPartPreview(part, values);
                    GUIUtility.ExitGUI();
                }
                if (GUILayout.Button("この動きを追加")) AddPart(part, values);
                EditorGUILayout.EndVertical();
            }
        }

        enum TemplateKind { Interact, Toggle, Sequence, Conditional, Cooldown, Send, Receive }
        const string DefaultTemplateMessage = "open";

        static bool IsTemplate(string data)
        {
            return data == "jcreatepp.template.action" || data == "jcreatepp.template.continuation" || data == "jcreatepp.template.condition" ||
                data == "jcreatepp.template.toggle" || data == "jcreatepp.template.cooldown";
        }

        void DrawTemplateButton(string title, string description, TemplateKind kind)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUILayout.Label(title, EditorStyles.boldLabel);
            GUILayout.Label(description, smallWrap);
            EnsureExample("empty:" + kind, kind, false);
            if (DrawExample("empty:" + kind)) QueueExample("empty:" + kind, () => ShowTemplatePreview(title, kind, "empty:" + kind));
            if (GUILayout.Button("見本を再生 ▶"))
            {
                ShowTemplatePreview(title, kind, "empty:" + kind, true);
                GUIUtility.ExitGUI();
            }
            var add = GUILayout.Button("この組み方を追加");
            EditorGUILayout.EndVertical();
            if (!add) return;
            if (AddTemplate(kind) == null) GUIUtility.ExitGUI();
            Commit("テンプレート「" + title + "」を追加");
            GUIUtility.ExitGUI();
        }

        BlockNode TemplateBlock(string type, string field = null, object value = null)
        {
            var template = new JsonObject();
            template["type"] = type;
            var node = ws.FromTemplate(template);
            if (field != null) node.Fields[field] = value;
            return node;
        }

        string UnusedTemplateName(string field, string name)
        {
            var used = new HashSet<string>();
            foreach (var node in ws.All())
                used.Add(node.Fields.String(field, "").Trim());
            if (field == "FLAG_NAME")
            {
                foreach (var node in ws.All())
                    if (node.Type == "jcreatepp_bool_var" || node.Type == "jcreatepp_set_bool_var")
                        used.Add(node.Fields.String("VAR_NAME", "").Trim());
            }
            if (!used.Contains(name)) return name;
            for (var suffix = 2; ; suffix++)
                if (!used.Contains(name + suffix)) return name + suffix;
        }

        BlockNode TemplateEvent(string type, string message = null)
        {
            foreach (var top in ws.Tops)
                if (top.Type == type && message == null) return top;
            var node = TemplateBlock(type, message != null ? "MESSAGE" : null, message);
            node.X = 40 - pan.x;
            node.Y = ws.Tops.Count == 0 ? 40 - pan.y : layout.Layout(ws.Tops).Bounds.Bottom + 24;
            ws.Tops.Add(node);
            return node;
        }

        static void AppendTemplateAction(BlockNode root, BlockNode action)
        {
            var body = root.SlotOrNew("DO");
            if (body.Block == null) body.Block = action;
            else body.Block.Last.Next = action;
        }

        BlockNode AddInteractTemplate(bool placeholder, bool reveal)
        {
            BlockNode existing = null;
            foreach (var top in ws.Tops)
            {
                if (top.Type != "jcreatepp_on_interact") continue;
                var disabled = top.Extra.Array("disabledReasons");
                if (existing != null || !top.Extra.Bool("enabled", true) || (disabled != null && disabled.Count > 0))
                {
                    notice = "インタラクト時を1つにし、有効にしてから、この動きを追加してください。";
                    Reveal(top.Id);
                    return null;
                }
                existing = top;
            }

            var target = existing ?? TemplateEvent("jcreatepp_on_interact");
            var slot = target.Slot("DO");
            var action = slot == null ? null : slot.Shown;
            if (placeholder && action == null && !target.Extra.Has("data"))
                target.Extra["data"] = "jcreatepp.template.action";
            else if (placeholder && action != null)
                notice = "インタラクト時の最後のブロックの下に、追加したい動作をつないでください。";
            ws.Relink();
            LoadMissingShapes(ws);
            canvasLayout = layout.Layout(ws.Tops);
            if (reveal) Reveal(action == null ? target.Id : action.Last.Id);
            return target;
        }

        BlockNode AddTemplate(TemplateKind kind, bool reveal = true)
        {
            if (kind == TemplateKind.Interact) return AddInteractTemplate(true, reveal);
            BlockNode target;
            if (kind == TemplateKind.Receive)
            {
                target = TemplateEvent("jcreatepp_on_receive", UnusedTemplateName("MESSAGE", DefaultTemplateMessage));
            }
            else
            {
                var interact = TemplateEvent("jcreatepp_on_interact");
                if (kind == TemplateKind.Send)
                {
                    target = TemplateBlock("jcreatepp_send_message_to_item", "ITEM_NAME", "receiver");
                    target.Fields["MESSAGE"] = DefaultTemplateMessage;
                    AppendTemplateAction(interact, target);
                }
                else if (kind == TemplateKind.Toggle)
                {
                    var name = UnusedTemplateName("FLAG_NAME", "動作中");
                    var toggle = TemplateBlock("jcreatepp_set_flag", "FLAG_NAME", name);
                    toggle.Fields["OPERATION"] = "toggle";
                    AppendTemplateAction(interact, toggle);
                    var update = TemplateEvent("jcreatepp_on_update");
                    target = TemplateBlock("jcreatepp_if");
                    AppendTemplateAction(update, target);
                    target.SlotOrNew("CONDITION").Block = TemplateBlock("jcreatepp_flag", "FLAG_NAME", name);
                }
                else
                {
                    target = TemplateBlock(kind == TemplateKind.Sequence ? "jcreatepp_sequence" : "jcreatepp_if");
                    AppendTemplateAction(interact, target);
                    if (kind == TemplateKind.Cooldown)
                    {
                        var name = UnusedTemplateName("COOLDOWN_NAME", "再使用");
                        var not = TemplateBlock("jcreatepp_not");
                        target.SlotOrNew("CONDITION").Block = not;
                        not.SlotOrNew("BOOL").Block = TemplateBlock("jcreatepp_cooldown_active", "COOLDOWN_NAME", name);
                        var timer = TemplateBlock("jcreatepp_start_cooldown", "COOLDOWN_NAME", name);
                        AppendTemplateAction(target, timer);
                        var seconds = TemplateBlock("math_number", "NUM", 3d);
                        seconds.IsShadow = true;
                        timer.SlotOrNew("SECONDS").Shadow = seconds;
                    }
                }
            }

            if (kind != TemplateKind.Send)
                target.Extra["data"] = "jcreatepp.template." + (kind == TemplateKind.Conditional ? "condition" :
                    kind == TemplateKind.Cooldown ? "cooldown" : kind == TemplateKind.Toggle ? "toggle" : "action");
            ws.Relink();
            LoadMissingShapes(ws);
            canvasLayout = layout.Layout(ws.Tops);
            if (reveal) Reveal(target.Id);
            return target;
        }

        void NumberInput(BlockNode node, string input, double value)
        {
            var number = TemplateBlock("math_number", "NUM", value);
            number.IsShadow = true;
            node.SlotOrNew(input).Shadow = number;
        }

        void FillReady(BlockNode target, TemplateKind kind)
        {
            if (kind == TemplateKind.Send) return;
            if (kind == TemplateKind.Conditional)
                target.SlotOrNew("CONDITION").Block = TemplateBlock("jcreatepp_bool_literal", "VALUE", "true");
            if (kind == TemplateKind.Toggle)
            {
                var spin = TemplateBlock("jcreatepp_continuous_rotation", "AXIS", "Y");
                NumberInput(spin, "SPEED", 90);
                AppendTemplateAction(target, spin);
            }
            else
            {
                var move = TemplateBlock(kind == TemplateKind.Sequence ? "jcreatepp_smooth_move_by" : "jcreatepp_add_position");
                NumberInput(move, "X", 0); NumberInput(move, "Y", 1); NumberInput(move, "Z", 0);
                if (kind == TemplateKind.Sequence)
                {
                    NumberInput(move, "DURATION", 1);
                    var back = TemplateBlock("jcreatepp_smooth_move_by");
                    NumberInput(back, "X", 0); NumberInput(back, "Y", -1); NumberInput(back, "Z", 0); NumberInput(back, "DURATION", 1);
                    move.Next = back;
                }
                AppendTemplateAction(target, move);
            }
            ws.Relink();
            LoadMissingShapes(ws);
        }

        void EnsureExample(string key, TemplateKind kind, bool ready)
        {
            if (examples.ContainsKey(key)) return;
            var original = ws;
            var oldPan = pan;
            var oldLayout = canvasLayout;
            try
            {
                ws = new BlockWorkspace();
                pan = Vector2.zero;
                var target = kind == TemplateKind.Interact ? AddInteractTemplate(!ready, false) : AddTemplate(kind, false);
                if (ready) FillReady(target, kind);
                examples[key] = ws;
            }
            finally { ws = original; pan = oldPan; canvasLayout = oldLayout; }
        }

        bool DrawExample(string key)
        {
            BlockWorkspace sample;
            if (!examples.TryGetValue(key, out sample)) return false;
            LoadMissingShapes(sample);
            var lr = layout.Layout(sample.Tops);
            var width = Math.Max(40f, paletteRect.width - 48f);
            var scale = Math.Min(1f, (width - 12f) / Math.Max(1f, lr.Bounds.W));
            var height = lr.Bounds.H * scale + 12f;
            var rect = GUILayoutUtility.GetRect(width, width, height, height);
            var hovered = Event.current.type == EventType.MouseMove && dragging == null &&
                paletteRect.Contains(windowMouse) && rect.Contains(Event.current.mousePosition);
            // Fit the whole example into its card; only the outer palette needs to scroll.
            GUI.BeginGroup(rect);
            var previous = GUI.matrix;
            try
            {
                GUI.matrix = previous * Matrix4x4.TRS(new Vector3(6, 6, 0), Quaternion.identity, new Vector3(scale, scale, 1));
                DrawLayout(lr, new Vector2(-lr.Bounds.X, -lr.Bounds.Y), false);
            }
            finally
            {
                GUI.matrix = previous;
                GUI.EndGroup();
            }
            var previewRect = GUILayoutUtility.GetRect(width, width, 140f, 140f);
            if (inlinePreview != null && inlinePreviewKey == key)
            {
                if (inlinePreview.Error != "")
                    GUI.Label(previewRect, new GUIContent("見本を再生できません。\n" + inlinePreview.Error,
                        inlinePreview.Error), EditorStyles.helpBox);
                else inlinePreview.DrawViewport(previewRect, false, true);
            }
            else if (Event.current.type == EventType.Repaint)
            {
                if (exampleStill == null)
                {
                    using (var stage = new PreviewStage())
                        exampleStill = stage.CaptureStill();
                }
                if (exampleStill != null)
                    GUI.DrawTexture(previewRect, exampleStill, ScaleMode.ScaleToFit, false, 0f, Color.white, 0f, 0f);
            }
            hovered |= Event.current.type == EventType.MouseMove && dragging == null &&
                paletteRect.Contains(windowMouse) && previewRect.Contains(Event.current.mousePosition);
            return hovered;
        }

        void DrawReadyCard(string title, string description, TemplateKind kind)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUILayout.Label(title, EditorStyles.boldLabel);
            GUILayout.Label(description, smallWrap);
            if (kind == TemplateKind.Send)
            {
                GUILayout.Label("① 別のアイテムに「合図を受けたら上に動く」を設定します。", smallWrap);
                GUILayout.Label("② 送信ブロックを選び、右の「送信先」で受信側を選びます。", smallWrap);
                GUILayout.Label("③ メッセージ名を送信側と受信側でそろえます。", smallWrap);
            }
            var key = "ready:" + kind;
            EnsureExample(key, kind, true);
            if (DrawExample(key)) QueueExample(key, () => ShowTemplatePreview(title, kind, key));
            if (GUILayout.Button("見本を再生 ▶"))
            {
                ShowTemplatePreview(title, kind, key, true);
                GUIUtility.ExitGUI();
            }
            var startQuickly = kind == TemplateKind.Interact && ws.Tops.Count == 0;
            var add = GUILayout.Button(startQuickly ? "この動きを使う" : "この動きを追加");
            EditorGUILayout.EndVertical();
            if (!add) return;
            var target = kind == TemplateKind.Interact ? AddInteractTemplate(false, false) : AddTemplate(kind, false);
            if (target == null) GUIUtility.ExitGUI();
            FillReady(target, kind);
            canvasLayout = layout.Layout(ws.Tops);
            Reveal(kind == TemplateKind.Interact ? target.Slot("DO").Block.Last.Id : target.Id);
            Commit("テンプレート「" + title + "」を追加");
            if (startQuickly && ConvertedNow() && result.Ok && result.Code != "")
            {
                quickStart = true;
                CloseExamplePreview();
                OpenEditingPreview();
                introMoveId = target.Slot("DO").Block.Last.Id;
            }
            if (kind == TemplateKind.Send)
                notice = "送信ブロックを選び、右の「送信先」で相手を選びます。受信側でも同じメッセージ名を使います。";
            else if (kind == TemplateKind.Receive)
                notice = "受信する合図は「" + target.Fields.String("MESSAGE", "") + "」です。送信側にも同じメッセージ名を入れてください。";
            GUIUtility.ExitGUI();
        }

        static string PartValuesJson(CoreHost.PartInfo part, Dictionary<string, string> values)
        {
            var o = new JsonObject();
            foreach (var p in part.Params)
            {
                if (p.Kind == "axis") o[p.Key] = values[p.Key];
                else o[p.Key] = double.Parse(values[p.Key], CultureInfo.InvariantCulture);
            }
            return Json.Write(o);
        }

        void AddPart(CoreHost.PartInfo part, Dictionary<string, string> values)
        {
            var r = core.AddPart(state.Json == "" ? "{}" : state.Json, part.Id, PartValuesJson(part, values));
            if (!r.Ok)
            {
                EditorUtility.DisplayDialog("Jcreate++", "部品を追加できませんでした: " + r.Error, "OK");
                if (core.IsStopped) EnsureCore();
                return;
            }
            try
            {
                ws = BlockWorkspace.FromJson(r.Json);
            }
            catch (FormatException ex)
            {
                EditorUtility.DisplayDialog("Jcreate++", "部品を追加できませんでした: " + ex.Message, "OK");
                return;
            }
            LoadMissingShapes(ws);
            Commit("部品「" + part.Label + "」を追加");
            notice = "部品「" + part.Label + "」を追加しました（元に戻す: Ctrl+Z）。";
        }

        // ── Results ─────────────────────────────────────────────────────

        void QueueExample(string key, Action show)
        {
            hoveringExample = true;
            if (inlinePreviewKey != key) pendingExample = show;
        }

        void ShowPartPreview(CoreHost.PartInfo part, Dictionary<string, string> values)
        {
            var useDefaults = values == null;
            if (useDefaults)
            {
                values = new Dictionary<string, string>();
                foreach (var parameter in part.Params) values[parameter.Key] = parameter.Default;
            }
            var sample = core.AddPart("{}", part.Id, PartValuesJson(part, values));
            if (!sample.Ok)
            {
                notice = "見本を作れませんでした: " + sample.Error;
                Repaint();
                return;
            }
            string secondsValue;
            double seconds = 0;
            if (values.TryGetValue("seconds", out secondsValue))
                double.TryParse(secondsValue, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);
            var cues = part.Id == "door" ? new[] { 0.5, seconds + 1.0 } : new[] { 0.5 };
            var duration = part.Id == "door" ? seconds * 2 + 2 : Math.Max(5, seconds + 1.5);
            var key = (useDefaults ? "part:" : "configured-part:") + part.Id;
            var hint = useDefaults ? "初期値の動きです。" : "カードで入力した設定の動きです。";
            ShowExamplePreview(key, part.Label, sample.Json, duration, cues, hint, pinned: !useDefaults);
        }

        void ShowTemplatePreview(string title, TemplateKind kind, string cardKey, bool pinned = false)
        {
            var key = "ready:" + kind;
            EnsureExample(key, kind, true);
            var hint = kind == TemplateKind.Conditional ? "条件が成立する例で箱を上げます。" :
                kind == TemplateKind.Toggle ? "クリックを2回再現し、回転の開始と停止を見せます。" :
                kind == TemplateKind.Cooldown ? "連打しても動かず、3秒後のクリックでまた動きます。" :
                kind == TemplateKind.Send ? "送信は「位置・変数・ログ」のログで確認できます。" :
                kind == TemplateKind.Receive ? "「" + DefaultTemplateMessage + "」が届くと、箱が上がります。" : "";
            var cues = kind == TemplateKind.Toggle ? new[] { 0.5, 2.5 } :
                kind == TemplateKind.Cooldown ? new[] { 0.5, 1.25, 3.75 } : new[] { 0.5 };
            ShowExamplePreview(cardKey, title, examples[key].ToJson(false), 5, cues, hint,
                kind == TemplateKind.Receive ? DefaultTemplateMessage : null, pinned);
        }

        void ShowExamplePreview(string key, string title, string json, double seconds, double[] cues,
            string hint = "", string message = null, bool pinned = false)
        {
            var sample = core.Convert(json);
            if (!sample.Ok || sample.Code == "")
            {
                notice = "見本をプレビューできませんでした: " + (sample.Ok ? string.Join("\n", sample.Errors.ToArray()) : sample.Error);
                Repaint();
                return;
            }
            if (!pinned)
            {
                if (inlinePreview == null)
                {
                    inlinePreview = new PreviewPanel();
                    inlinePreview.Enable(Repaint);
                }
                inlinePreviewKey = key;
                inlinePreview.PlayLoop(sample.Code, seconds, cues, message);
                Repaint();
                return;
            }

            if (preview != null) preview.Pause();
            if (examplePreview == null)
            {
                examplePreview = new PreviewPanel();
                examplePreview.Enable(Repaint);
            }
            examplePreviewTitle = title;
            examplePreviewHint = hint;
            examplePreviewScroll = Vector2.zero;
            examplePreview.PlayLoop(sample.Code, seconds, cues, message);
            Repaint();
        }

        void CloseExamplePreview()
        {
            if (examplePreview == null) return;
            examplePreview.Disable();
            examplePreview = null;
        }

        void CloseInlinePreview()
        {
            pendingExample = null;
            inlinePreviewKey = null;
            if (inlinePreview == null) return;
            inlinePreview.Disable();
            inlinePreview = null;
        }

        bool HasMotionSuggestions()
        {
            return result != null && !convertPending && resultJson == state.Json &&
                (result.MotionSuggestions.Count > 0 || result.MotionIssues.Count > 0);
        }

        void DrawEventOverlap()
        {
            if (overlapFrameId == "" || overlapCardVisible || dragging != null) return;
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("このイベントをきっかけに動き始めますか？", EditorStyles.wordWrappedLabel);
            EditorGUILayout.HelpBox("組み替えると、イベントが起きるまで動きは止まっています。", MessageType.Info);
            var trigger = ws.Find(overlapTriggerId);
            DrawEventOverlapChoice(overlapStart, MotionChoiceLabel(trigger, false));
            if (!IsStartupTrigger(trigger) &&
                (overlapToggle.Ok || overlapStart.Ok || overlapToggle.Error != overlapStart.Error || overlapToggle.BlockId != overlapStart.BlockId))
                DrawEventOverlapChoice(overlapToggle, MotionChoiceLabel(trigger, true));
            if (GUILayout.Button(EventOverlapDismissLabel())) DismissEventOverlap();
            EditorGUILayout.EndVertical();
        }

        bool HasMultipleFrameEvents()
        {
            var count = 0;
            foreach (var block in ws.Tops)
                if (block.Type == "jcreatepp_on_update" && ++count > 1) return true;
            return false;
        }

        string EventOverlapDismissLabel()
        {
            return HasMultipleFrameEvents() ? "提案を閉じる" : "別々のイベントとして使う";
        }

        void DismissEventOverlap()
        {
            var multipleFrames = HasMultipleFrameEvents();
            ClearEventOverlap();
            notice = multipleFrames ? "書き出すには、毎フレームを1つにまとめてください。" : "別々のイベントとして残しました。";
            Repaint();
            GUIUtility.ExitGUI();
        }

        void DrawEventOverlapChoice(CoreHost.AddPartResult repair, string label)
        {
            if (!repair.Ok)
            {
                DrawMotionIssue(new CoreHost.MotionIssue {
                    Id = repair.BlockId != "" && ws.Find(repair.BlockId) != null ? repair.BlockId : overlapFrameId,
                    Reason = repair.Error,
                });
                return;
            }
            if (!GUILayout.Button(label)) return;
            ApplyEventOverlap(repair);
        }

        void ApplyEventOverlap(CoreHost.AddPartResult repair)
        {
            try
            {
                var next = BlockWorkspace.FromJson(repair.Json);
                LoadMissingShapes(next);
                PlaceRepairedFrame(next, repair.GuardId);
                ws = next;
                Commit("イベントから続く動きに組み替え");
                notice = "イベント時にフラグを設定し、毎フレームで動きを続ける形にしました。";
                Reveal(repair.GuardId);
            }
            catch (FormatException)
            {
                notice = "組み替えたブロックを読み込めませんでした。";
            }
            GUIUtility.ExitGUI();
        }

        void PlaceRepairedFrame(BlockWorkspace next, string guardId)
        {
            var frame = next.Find(guardId);
            while (frame != null && frame.Parent != null) frame = frame.Parent;
            if (frame == null || frame.Type != "jcreatepp_on_update") return;

            var bounds = layout.Layout(new[] { frame }).DrawnBounds();
            var inRow = new List<Box>();
            var clickRight = bounds.X;
            var overlaps = false;
            foreach (var other in next.Tops)
            {
                if (other == frame) continue;
                var box = layout.Layout(new[] { other }).DrawnBounds();
                if (other.Id == overlapTriggerId) clickRight = box.Right;
                if (box.Y >= bounds.Bottom || box.Bottom <= bounds.Y) continue;
                inRow.Add(box);
                overlaps |= box.X < bounds.Right && box.Right > bounds.X;
            }
            var independent = frame.Id == overlapFrameId;
            if (!independent && !overlaps) return;
            const float gap = 24;
            var left = independent ? clickRight + gap : bounds.X;
            inRow.Sort((a, b) => a.X.CompareTo(b.X));
            foreach (var box in inRow)
            {
                if (left + bounds.W + gap <= box.X) break;
                if (left < box.Right + gap) left = box.Right + gap;
            }
            frame.X += left - bounds.X;
        }

        void DrawMotionIssue(CoreHost.MotionIssue issue)
        {
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.HelpBox(issue.Reason, MessageType.Info);
            if (GUILayout.Button("見る", EditorStyles.miniButton, GUILayout.Width(42))) Reveal(issue.Id);
            EditorGUILayout.EndHorizontal();
        }

        void DrawMotionSuggestions()
        {
            if (!HasMotionSuggestions()) return;
            if (motionCardId != "" && result.MotionSuggestions.Count == 1 && result.MotionIssues.Count == 0) return;
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("イベントの後も動かしますか？", EditorStyles.wordWrappedLabel);
            foreach (var suggestion in result.MotionSuggestions)
            {
                if (motionCardId == suggestion.Id) continue;
                var trigger = ws.Find(suggestion.Id);
                EditorGUILayout.LabelField(suggestion.Label, EditorStyles.wordWrappedLabel);
                EditorGUILayout.HelpBox("続く動きを毎フレームにまとめます。条件の判定やほかの動作は元のイベントで行います。", MessageType.Info);
                if (suggestion.Start != null) DrawMotionIssue(suggestion.Start);
                else if (GUILayout.Button(MotionChoiceLabel(trigger, false), GUILayout.Height(25)))
                {
                    ApplyMotionSuggestion(suggestion.Id, false);
                    GUIUtility.ExitGUI();
                }
                if (IsStartupTrigger(trigger)) continue;
                if (suggestion.Toggle != null)
                {
                    if (suggestion.Start == null || suggestion.Start.Reason != suggestion.Toggle.Reason || suggestion.Start.Id != suggestion.Toggle.Id)
                        DrawMotionIssue(suggestion.Toggle);
                }
                else if (GUILayout.Button(MotionChoiceLabel(trigger, true)))
                {
                    ApplyMotionSuggestion(suggestion.Id, true);
                    GUIUtility.ExitGUI();
                }
            }
            if (result.MotionIssues.Count > 0 && result.MotionSuggestions.Count > 0)
                EditorGUILayout.LabelField("適用後も確認が必要な動きがあります。", EditorStyles.wordWrappedLabel);
            foreach (var issue in result.MotionIssues) DrawMotionIssue(issue);
            EditorGUILayout.EndVertical();
        }

        static bool IsStartupTrigger(BlockNode node)
        {
            return node != null && node.Root.Type == "jcreatepp_on_start";
        }

        static string MotionChoiceLabel(BlockNode node, bool toggle)
        {
            var isInteract = node != null && node.Root.Type == "jcreatepp_on_interact";
            var label = toggle ? "イベントで開始・停止" : "イベントで開始";
            return toggle == isInteract ? label + "（おすすめ）" : label;
        }

        void DrawMotionCard(Rect canvas)
        {
            var startsOnce = overlapStart != null && IsStartupTrigger(ws.Find(overlapTriggerId));
            var eventOverlap = overlapStart != null && overlapStart.Ok && (startsOnce || overlapToggle.Ok);
            CoreHost.MotionSuggestion suggestion = null;
            if (!eventOverlap)
            {
                if (!HasMotionSuggestions()) return;
                var selected = Selected();
                var selectedRoot = selected == null ? null : selected.Root;
                foreach (var candidate in result.MotionSuggestions)
                {
                    if (candidate.Start != null || candidate.Toggle != null) continue;
                    var candidateNode = ws.Find(candidate.Id);
                    BlockBox candidateBox;
                    if (candidateNode == null || !canvasLayout.ByNode.TryGetValue(candidateNode, out candidateBox) ||
                        !Overlaps(canvas, ToRect(candidateBox.Box, pan))) continue;
                    if (suggestion == null) suggestion = candidate;
                    if (candidateNode.Root != selectedRoot) continue;
                    suggestion = candidate;
                    break;
                }
                if (suggestion == null) return;
            }
            var node = ws.Find(eventOverlap ? overlapFrameId : suggestion.Id);
            BlockBox anchor;
            if (node == null || !canvasLayout.ByNode.TryGetValue(node, out anchor)) return;
            if (!eventOverlap) startsOnce = IsStartupTrigger(node);
            var bounds = ToRect(anchor.Box, pan);
            if (!Overlaps(canvas, bounds)) return;

            var card = PositionMotionCard(canvas, bounds, eventOverlap, startsOnce);
            if (card.width == 0) return;
            var width = card.width;
            var cardX = card.x;
            var cardY = card.y;
            EditorGUI.DrawRect(card, CanvasColour);
            Outline(card, SelectColour, 1, 3);
            GUI.Label(new Rect(cardX + 10, cardY + 7, width - 20, 24),
                eventOverlap ? "このイベントをきっかけに動き始めますか？" : "イベントの後も動かしますか？", EditorStyles.wordWrappedLabel);
            GUI.Label(new Rect(cardX + 10, cardY + 31, width - 20, eventOverlap ? 39 : 20),
                eventOverlap ? "組み替えると、イベントが起きるまで動きは止まっています。" : "続く動きを毎フレームにまとめます。",
                EditorStyles.wordWrappedMiniLabel);
            var buttonY = cardY + (eventOverlap ? 75 : 56);
            var trigger = eventOverlap ? ws.Find(overlapTriggerId) : node;
            var start = GUI.Button(new Rect(cardX + 10, buttonY, width - 20, 23), MotionChoiceLabel(trigger, false));
            var toggle = !startsOnce && GUI.Button(new Rect(cardX + 10, buttonY + 27, width - 20, 23), MotionChoiceLabel(trigger, true));
            if (eventOverlap && GUI.Button(new Rect(cardX + 10, buttonY + (startsOnce ? 27 : 54), width - 20, 23), EventOverlapDismissLabel()))
                DismissEventOverlap();
            if (start || toggle)
            {
                if (eventOverlap) ApplyEventOverlap(toggle ? overlapToggle : overlapStart);
                else ApplyMotionSuggestion(suggestion.Id, toggle);
                GUIUtility.ExitGUI();
            }
            var e = Event.current;
            if ((e.type == EventType.MouseDown || e.type == EventType.ScrollWheel) && card.Contains(e.mousePosition)) e.Use();
            overlapCardVisible = eventOverlap;
            if (!eventOverlap) motionCardId = suggestion.Id;
        }

        Rect PositionMotionCard(Rect canvas, Rect bounds, bool eventOverlap, bool startsOnce)
        {
            const float gap = 10f;
            var width = Math.Min(312f, canvas.width - 2 * gap);
            var height = (eventOverlap ? 158f : 116f) - (startsOnce ? 27f : 0f);
            if (width < 160f || height > canvas.height - 2 * gap) return new Rect();
            var alignedX = Mathf.Clamp(bounds.x, gap, canvas.width - width - gap);
            var alignedY = Mathf.Clamp(bounds.y, gap, canvas.height - height - gap);
            var nearby = new[]
            {
                new Rect(alignedX, bounds.y + bounds.height + gap, width, height),
                new Rect(bounds.x + bounds.width + gap, alignedY, width, height),
                new Rect(bounds.x - width - gap, alignedY, width, height),
                new Rect(alignedX, bounds.y - height - gap, width, height)
            };
            foreach (var option in nearby)
                if (CanPlaceMotionCard(option, canvas)) return option;
            foreach (var option in nearby)
            {
                var x = Mathf.Clamp(option.x, gap, canvas.width - width - gap);
                var y = Mathf.Clamp(option.y, gap, canvas.height - height - gap);
                var clamped = new Rect(x, y, width, height);
                if (!Overlaps(clamped, bounds)) return clamped;
            }
            return new Rect();
        }

        static bool Overlaps(Rect a, Rect b)
        {
            return a.x < b.x + b.width && a.x + a.width > b.x &&
                a.y < b.y + b.height && a.y + a.height > b.y;
        }

        bool CanPlaceMotionCard(Rect card, Rect canvas)
        {
            if (card.x < 0 || card.y < 0 || card.x + card.width > canvas.width ||
                card.y + card.height > canvas.height) return false;
            foreach (var block in canvasLayout.Blocks)
            {
                var bounds = ToRect(block.Box, pan);
                if (Overlaps(card, bounds)) return false;
            }
            return true;
        }

        void ApplyMotionSuggestion(string blockId, bool toggle)
        {
            if (dragging != null || resultJson != state.Json || !EnsureCore()) return;
            var repaired = core.RepairMotion(resultJson, blockId, toggle ? "toggle" : "start");
            if (!repaired.Ok)
            {
                notice = repaired.Error;
                Repaint();
                return;
            }
            BlockWorkspace next;
            try { next = BlockWorkspace.FromJson(repaired.Json); }
            catch (FormatException)
            {
                notice = "組み替えたブロックを読み込めませんでした。";
                return;
            }
            LoadMissingShapes(next);
            ws = next;
            Commit("継続動作の組み方を変更");
            notice = toggle
                ? "イベントで動作をオン・オフに切り替え、オンの間は毎フレーム動くように組み替えました。"
                : "イベントで動作をオンにし、オンの間は毎フレーム動くように組み替えました。";
            Reveal(blockId);
        }

        void DrawResults()
        {
            GUILayout.BeginArea(resultRect, EditorStyles.helpBox);
            if (examplePreview != null)
            {
                var backLabel = HasMotionSuggestions() ? "編集中の動きに戻って組み方の提案を見る" : "編集中の動きに戻る";
                if (GUILayout.Button(backLabel, EditorStyles.miniButton))
                {
                    CloseExamplePreview();
                    GUIUtility.ExitGUI();
                }
                examplePreviewScroll = EditorGUILayout.BeginScrollView(examplePreviewScroll);
                EditorGUILayout.LabelField("見本: " + examplePreviewTitle, EditorStyles.wordWrappedLabel);
                EditorGUILayout.LabelField("ループ再生中。再生ボタンで一時停止できます。", EditorStyles.wordWrappedMiniLabel);
                if (examplePreviewHint != "") EditorGUILayout.LabelField(examplePreviewHint, EditorStyles.wordWrappedMiniLabel);
                if (notice != "") EditorGUILayout.HelpBox(notice, MessageType.Info);
                DrawPreviewSizeButton();
                examplePreview.Draw(resultRect.width - 22f, true, expandPreview);
                EditorGUILayout.EndScrollView();
                GUILayout.EndArea();
                return;
            }
            resultScroll.x = 0;
            resultScroll = EditorGUILayout.BeginScrollView(resultScroll, GUILayout.Width(resultRect.width - 8));
            // Keep controls inside the panel; only the code below may scroll horizontally.
            EditorGUILayout.BeginVertical(GUILayout.Width(resultRect.width - 30));
            if (problem != "") EditorGUILayout.HelpBox(problem, MessageType.Error);
            if (notice != "") EditorGUILayout.HelpBox(notice, MessageType.None);
            var introMove = introMoveId == "" ? null : ws.Find(introMoveId);
            if (introMove != null && introMove.Parent != null && introMove.Parent.Type == "jcreatepp_on_interact")
                EditorGUILayout.HelpBox("右の「クリックして再生」で箱が上がります。確認したらオブジェクトに設定できます。", MessageType.None);

            DrawEventOverlap();
            DrawMotionSuggestions();

            EditorGUILayout.LabelField("① 動きを付けるオブジェクト", EditorStyles.boldLabel);
            var proposedTarget = (GameObject)EditorGUILayout.ObjectField(editingTarget, typeof(GameObject), true);
            if (proposedTarget != editingTarget)
            {
                SelectEditingTarget(proposedTarget);
                GUIUtility.ExitGUI();
            }
            if (editingTarget == null && Selection.activeGameObject != null && !EditorUtility.IsPersistent(Selection.activeGameObject) &&
                GUILayout.Button("選択中の「" + Selection.activeGameObject.name + "」を使う"))
            {
                SelectEditingTarget(Selection.activeGameObject);
                GUIUtility.ExitGUI();
            }
            if (editingTarget == null && GUILayout.Button("箱を作る", EditorStyles.miniButton))
            {
                CreateBox();
                GUIUtility.ExitGUI();
            }
            EditorGUILayout.LabelField("② 左のテンプレートで動きを選ぶ", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("見本を選んで追加し、数値を変えます。慣れてきたら他のタブからブロックを足せます。", EditorStyles.wordWrappedMiniLabel);
            DrawReferencePicker();
            if (result == null || convertPending)
            {
                EditorGUILayout.LabelField("変換しています…", EditorStyles.miniLabel);
            }
            else if (!result.Ok)
            {
                EditorGUILayout.HelpBox(result.Error, MessageType.Error);
            }
            else
            {
                if (result.Errors.Count > 0)
                {
                    EditorGUILayout.LabelField("変換できないところ", EditorStyles.miniBoldLabel);
                    foreach (var err in result.Errors) EditorGUILayout.HelpBox(err, MessageType.Error);
                    foreach (var node in ws.All())
                    {
                        var data = node.Extra.String("data", "");
                        if (!IsTemplate(data)) continue;
                        var body = node.Slot("DO");
                        var action = body == null ? null : body.Block;
                        if (data == "jcreatepp.template.cooldown" && action != null && action.Type == "jcreatepp_start_cooldown")
                            action = action.Next;
                        var condition = node.Slot("CONDITION");
                        if ((action == null || (data == "jcreatepp.template.condition" && (condition == null || condition.Shown == null))) &&
                            GUILayout.Button("テンプレートの空欄へ移動", EditorStyles.miniButton))
                            Reveal(node.Id);
                    }
                }
                foreach (var w in result.Warnings)
                {
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.HelpBox(w.Text, MessageType.Warning);
                    if (w.BlockId != "" && GUILayout.Button(new GUIContent("見る", "このブロックを選んで表示します"), GUILayout.Width(40), GUILayout.Height(38))) Reveal(w.BlockId);
                    EditorGUILayout.EndHorizontal();
                }
                if (result.Code == "" && result.Errors.Count == 0) EditorGUILayout.HelpBox("まだコードになるブロックがありません。イベントのブロック（開始時 など）を置いて、中に動作をつなげてください。", MessageType.Info);
                if (result.SizeText != "") EditorGUILayout.LabelField("大きさ: " + result.SizeText, EditorStyles.miniLabel);
                if (result.OverCraftItemLimit) EditorGUILayout.HelpBox("クラフトアイテムの上限を超えています（ワールドに置くアイテムなら使えます）。", MessageType.Warning);
            }

            EditorGUILayout.Space();
            var hasCode = result != null && result.Ok && result.Code != "" && !convertPending;
            using (new EditorGUI.DisabledScope(!hasCode))
            {
                if (GUILayout.Button(new GUIContent(preview == null ? "③ 動きを試す" : "③ 最新の動きを試す", EditorGUIUtility.IconContent("PlayButton").image, "右側の箱で動きを確かめます。シーン内のアイテムは変更しません。"), GUILayout.Height(26)))
                {
                    OpenEditingPreview();
                    GUIUtility.ExitGUI();
                }
            }

            if (quickStart) DrawEditingPreview();
            EditorGUILayout.Space();
            var go = editingTarget;
            var canApply = hasCode && go != null && !EditorUtility.IsPersistent(go);
            var quickPath = canApply ? QuickStartDestination() : "";
            if (quickPath != "")
                EditorGUILayout.LabelField("保存先 " + quickPath + " と同名の .json", EditorStyles.wordWrappedMiniLabel);
            if (canApply && NeedsTargetCopy(go))
                EditorGUILayout.LabelField("開いた元のファイルを残し、「" + go.name + "」用に別名で保存します。", EditorStyles.wordWrappedMiniLabel);
            using (new EditorGUI.DisabledScope(!canApply))
            {
                var label = quickPath != "" ? "「" + go.name + "」に動きを付ける" :
                    go != null && !EditorUtility.IsPersistent(go) ? "④ 保存して「" + go.name + "」に設定" : "④ 保存してオブジェクトに設定";
                if (GUILayout.Button(new GUIContent(label, "コードを .js に書き出して、Item / Scriptable Item などを付けます。Ctrl+Z で戻るのはアイテムへの設定です。"), GUILayout.Height(26)))
                {
                    ApplyToSelection();
                    GUIUtility.ExitGUI();
                }
            }
            if (quickPath != "" && GUILayout.Button("保存先を変更して設定…", EditorStyles.miniButton))
            {
                ApplyToSelection(true);
                GUIUtility.ExitGUI();
            }
            if (go == null || EditorUtility.IsPersistent(go)) EditorGUILayout.LabelField("①にシーン内のオブジェクトを入れてください。", EditorStyles.wordWrappedMiniLabel);
            using (new EditorGUI.DisabledScope(!hasCode))
            {
                if (GUILayout.Button(new GUIContent("ファイルだけ保存する...", "同名の .js と編集用 .json を一緒に保存します。オブジェクトには設定しません。"), EditorStyles.miniButton))
                {
                    var asset = WriteScript(true);
                    if (asset != null) notice = "動きを保存しました（JS と編集用 JSON）: " + AssetDatabase.GetAssetPath(asset);
                    GUIUtility.ExitGUI();
                }
            }
            EditorGUILayout.LabelField("保存時に JS と編集用 JSON を一緒に作ります。先に JSON を用意する必要はありません。", EditorStyles.wordWrappedMiniLabel);
            if (lastWrittenScript != null &&
                GUILayout.Button(new GUIContent("書き出した JavaScript を開く", AssetDatabase.GetAssetPath(lastWrittenScript)), EditorStyles.miniButton))
            {
                if (!AssetDatabase.OpenAsset(lastWrittenScript))
                    notice = "JavaScript を開けませんでした: " + AssetDatabase.GetAssetPath(lastWrittenScript);
            }
            if (!quickStart) DrawEditingPreview();

            if (applyResult != null)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("設定したこと" + (applyTarget != null ? "（" + applyTarget.name + "）" : ""), EditorStyles.boldLabel);
                foreach (var line in applyResult.Done) EditorGUILayout.LabelField("・" + line, EditorStyles.wordWrappedMiniLabel);
                foreach (var line in applyResult.Warnings) EditorGUILayout.HelpBox(line, MessageType.Warning);
                if (applyTarget != null && hasCode)
                {
                    foreach (var check in SetupChecks.Run(applyTarget, ScriptAnalysis.Analyze(result.Code)))
                    {
                        EditorGUILayout.HelpBox(check.Text, check.Ok ? MessageType.None : MessageType.Warning);
                    }
                }
            }

            if (hasCode && result.SetupJson != "")
            {
                EditorGUILayout.Space();
                showSetup = EditorGUILayout.Foldout(showSetup, "アイテムに必要なもの", true);
                if (showSetup) DrawSetup(result.SetupJson);
            }

            if (hasCode)
            {
                EditorGUILayout.Space();
                showCode = EditorGUILayout.Foldout(showCode, "できたコード（Cluster Script）", true);
                if (showCode)
                {
                    var style = new GUIStyle(EditorStyles.textArea) { wordWrap = false, fontSize = 11 };
                    codeScroll = EditorGUILayout.BeginScrollView(codeScroll, GUILayout.Width(resultRect.width - 34), GUILayout.Height(180));
                    var size = style.CalcSize(new GUIContent(result.Code));
                    EditorGUILayout.SelectableLabel(result.Code, style, GUILayout.Height(size.y + 4), GUILayout.MinWidth(size.x));
                    EditorGUILayout.EndScrollView();
                }
            }
            EditorGUILayout.EndVertical();
            EditorGUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        void DrawEditingPreview()
        {
            if (preview == null) return;
            EditorGUILayout.Space();
            var auto = EditorGUILayout.ToggleLeft("編集したらプレビューを更新", autoPreview, EditorStyles.miniLabel);
            if (auto != autoPreview)
            {
                autoPreview = auto;
                SyncPreview();
            }
            if (GUILayout.Button("プレビューを閉じる", EditorStyles.miniButton))
            {
                preview.Disable();
                preview = null;
                GUIUtility.ExitGUI();
            }
            DrawPreviewSizeButton();
            preview.Draw(resultRect.width - 22f, true, expandPreview, convertPending);
            EditorGUILayout.Space();
        }

        void OpenEditingPreview()
        {
            if (preview == null)
            {
                preview = new PreviewPanel();
                preview.Enable(Repaint);
            }
            preview.ShowCode(result.Code);
        }

        void CreateBox()
        {
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            const string action = "Jcreate++ 箱を作る";
            Undo.SetCurrentGroupName(action);
            var box = new GameObject("箱");
            var selected = Selection.activeGameObject;
            if (selected != null && selected.scene == box.scene)
                box.transform.position = selected.transform.position + new Vector3(2, 0, 0);
            Undo.RegisterCreatedObjectUndo(box, action);
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Undo.RegisterCreatedObjectUndo(cube, action);
            Undo.SetTransformParent(cube.transform, box.transform, action);
            Undo.RecordObject(cube.transform, action);
            cube.transform.localPosition = Vector3.zero;
            Undo.AddComponent<Item>(box);
            SelectEditingTarget(box);
            if (editingTarget != box)
            {
                Undo.RevertAllDownToGroup(group);
                return;
            }
            Undo.CollapseUndoOperations(group);
            Selection.activeGameObject = box;
        }

        void DrawReferencePicker()
        {
            var block = Selected();
            if (block == null || (block.Type != "jcreatepp_send_message_to_item" &&
                block.Type != "jcreatepp_send_message_to_item_once" &&
                block.Type != "jcreatepp_send_message_value_to_item" &&
                block.Type != "jcreatepp_send_message_value_to_item_once")) return;

            if (editingTarget == null || EditorUtility.IsPersistent(editingTarget))
            {
                EditorGUILayout.LabelField("先に送信側のオブジェクトを選んでください。", EditorStyles.wordWrappedMiniLabel);
                return;
            }

            var id = block.Fields.String("ITEM_NAME", "");
            GameObject receiver = null;
            var references = editingTarget.GetComponent<WorldItemReferenceList>();
            if (references != null)
                foreach (var entry in references.WorldItemReferences)
                    if (entry != null && entry.Id == id && entry.Item as UnityEngine.Object != null)
                    {
                        receiver = ((Item)entry.Item).gameObject;
                        break;
                    }

            var next = (GameObject)EditorGUILayout.ObjectField(new GUIContent("送信先"), receiver, typeof(GameObject), true);
            if (next != null && next != receiver)
            {
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                Undo.SetCurrentGroupName("Jcreate++ 送信先を登録");
                var registeredId = ItemSetup.RegisterWorldReference(editingTarget, next, id);
                if (registeredId == null)
                {
                    Undo.RevertAllDownToGroup(group);
                    notice = "送信先を登録できませんでした。送信側とは別の、同じシーンのオブジェクトを選んでください。";
                }
                else
                {
                    block.Fields["ITEM_NAME"] = registeredId;
                    Commit("送信先を選ぶ", false);
                    Undo.CollapseUndoOperations(group);
                    notice = "送信先に「" + next.name + "」を登録しました。";
                }
                GUIUtility.ExitGUI();
            }

            var ids = SetupChecks.AssignedWorldReferenceIds(editingTarget);
            if (ids.Count == 0) return;
            var current = ids.IndexOf(id);
            var options = new List<string> { "登録済みの参照を選ぶ…" };
            options.AddRange(ids);
            var chosen = EditorGUILayout.Popup("送信先の参照 ID", current + 1, options.ToArray());
            if (chosen <= 0 || chosen == current + 1 || chosen > ids.Count) return;
            block.Fields["ITEM_NAME"] = ids[chosen - 1];
            Commit("送信先を選ぶ");
        }

        void DrawPreviewSizeButton()
        {
            if (!GUILayout.Button(expandPreview ? "元の大きさに戻す" : "プレビューを広げる", EditorStyles.miniButton)) return;
            expandPreview = !expandPreview;
            Repaint();
            GUIUtility.ExitGUI();
        }

        void DrawSetup(string setupJson)
        {
            var o = Json.TryParse(setupJson) as JsonObject;
            if (o == null) return;
            var components = o.Array("components");
            if (components != null && components.Count > 0)
            {
                var names = new List<string>();
                foreach (var c in components) names.Add(c as string ?? "");
                EditorGUILayout.LabelField("コンポーネント: " + string.Join(" / ", names.ToArray()), EditorStyles.wordWrappedMiniLabel);
            }
            Lines(o.Array("problems"), MessageType.Error);
            Lines(o.Array("checks"), MessageType.Info);
            var blockers = o.Array("craftItemBlockers");
            if (blockers != null && blockers.Count > 0)
            {
                EditorGUILayout.LabelField("クラフトアイテムにできない理由", EditorStyles.miniBoldLabel);
                Lines(blockers, MessageType.None);
            }
        }

        static void Lines(List<object> lines, MessageType type)
        {
            if (lines == null) return;
            foreach (var line in lines)
            {
                var s = line as string;
                if (!string.IsNullOrEmpty(s)) EditorGUILayout.HelpBox(s, type);
            }
        }
    }
}
