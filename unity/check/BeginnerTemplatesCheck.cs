using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Jcreatepp.Editor.Blocks;
using UnityEngine;

// Runs against Unity stubs; generated JSON is then converted by the actual block core in Node.
class BeginnerTemplatesCheck
{
    static int Main(string[] args)
    {
        try { Check(args); return 0; }
        catch (Exception e)
        {
            Console.Error.WriteLine((e.InnerException ?? e).Message);
            return 1;
        }
    }

    static void Check(string[] args)
    {
        Directory.CreateDirectory(args[0]);
        var type = typeof(BlockEditorWindow);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (var name in new[] { "preview", "examplePreview", "inlinePreview" })
            if (!type.GetField(name, flags).IsNotSerialized)
                throw new Exception("live preview panels must not be restored by a Unity script reload");
        var cardWindow = new BlockEditorWindow();
        var cardLayout = new LayoutResult();
        cardLayout.Blocks.Add(new BlockBox { Box = new Box(320, 100, 100, 60) });
        cardLayout.Bounds = new Box(320, 100, 20, 20);
        if (cardLayout.DrawnBounds().Right != 420) throw new Exception("drawn bounds must include blocks outside the event frame");
        type.GetField("canvasLayout", flags).SetValue(cardWindow, cardLayout);
        type.GetField("pan", flags).SetValue(cardWindow, Vector2.zero);
        var canPlace = type.GetMethod("CanPlaceMotionCard", flags);
        var canvas = new Rect(0, 0, 900, 600);
        if ((bool)canPlace.Invoke(cardWindow, new object[] { new Rect(300, 90, 312, 116), canvas }) ||
            (bool)canPlace.Invoke(cardWindow, new object[] { new Rect(700, 90, 312, 116), canvas }) ||
            !(bool)canPlace.Invoke(cardWindow, new object[] { new Rect(450, 90, 312, 116), canvas }))
            throw new Exception("motion card must fit the canvas and avoid all blocks");
        var position = type.GetMethod("PositionMotionCard", flags);
        var narrowCanvas = new Rect(0, 0, 270, 400);
        var wideBlock = new Rect(10, 30, 360, 40);
        var narrowCard = (Rect)position.Invoke(cardWindow, new object[] { narrowCanvas, wideBlock, false, false });
        if (narrowCard.width != 250 || narrowCard.y <= wideBlock.y + wideBlock.height ||
            narrowCard.x + narrowCard.width > narrowCanvas.width)
            throw new Exception("motion assist must fit below the target in a narrow canvas");

        var stalePreview = new Jcreatepp.Editor.Preview.PreviewPanel();
        var previewType = stalePreview.GetType();
        previewType.GetField("blockCode", flags).SetValue(stalePreview, "previous code");
        previewType.GetField("playing", flags).SetValue(stalePreview, true);
        stalePreview.SyncBlockCode("", true, "apply a suggestion");
        if ((bool)previewType.GetField("playing", flags).GetValue(stalePreview) ||
            (string)previewType.GetField("blockStale", flags).GetValue(stalePreview) != "apply a suggestion")
            throw new Exception("stale preview must pause and keep recovery guidance");
        Console.WriteLine("motion card placement and stale preview checked");
        var mouth = new Box(20, 35, 80, 22);
        if (!BlockEditorWindow.HeaderInMouth(new Box(23, 37, 22, 18), mouth) ||
            !BlockEditorWindow.HeaderInMouth(new Box(12, 25, 24, 18), mouth) ||
            BlockEditorWindow.HeaderInMouth(new Box(5, 21, 16, 15), mouth) ||
            BlockEditorWindow.HeaderInMouth(new Box(-400, 37, 430, 18), mouth) ||
            BlockEditorWindow.HeaderInMouth(new Box(23, 13, 22, 18), mouth) ||
            BlockEditorWindow.HeaderInMouth(new Box(4, 21, 16, 15), mouth) ||
            BlockEditorWindow.HeaderInMouth(new Box(104, 37, 22, 18), mouth))
            throw new Exception("overlap placement must enter the statement mouth");
        var switching = new BlockEditorWindow();
        var oldTarget = new GameObject("A");
        var newTarget = new GameObject("B");
        var oldState = new BlockEditorState { Json = "saved A" };
        type.GetField("state", flags).SetValue(switching, oldState);
        type.GetField("editingTarget", flags).SetValue(switching, oldTarget);
        type.GetField("assetPath", flags).SetValue(switching, "Assets/A.json");
        type.GetField("savedJson", flags).SetValue(switching, "saved A");
        var needsTargetCopy = type.GetMethod("NeedsTargetCopy", flags);
        if (!(bool)needsTargetCopy.Invoke(switching, new object[] { oldTarget }))
            throw new Exception("an opened file not linked to the target must be saved separately");
        type.GetMethod("SwitchTarget", flags).Invoke(switching, new object[] { newTarget });
        if ((string)type.GetField("assetPath", flags).GetValue(switching) != "" || oldState.Json != "" ||
            !ReferenceEquals(newTarget, type.GetField("editingTarget", flags).GetValue(switching)))
            throw new Exception("target switch retained A's source or destination");
        if ((bool)needsTargetCopy.Invoke(switching, new object[] { newTarget }))
            throw new Exception("a new workspace must not be treated as another file");
        var detached = new BlockEditorWindow();
        var detachedState = new BlockEditorState { Json = "opened blocks" };
        type.GetField("state", flags).SetValue(detached, detachedState);
        type.GetField("assetPath", flags).SetValue(detached, "Assets/B.json");
        type.GetMethod("SelectEditingTarget", flags).Invoke(detached, new object[] { newTarget });
        if (detachedState.Json != "opened blocks" ||
            !ReferenceEquals(newTarget, type.GetField("editingTarget", flags).GetValue(detached)) ||
            !(bool)needsTargetCopy.Invoke(detached, new object[] { newTarget }))
            throw new Exception("assigning an initial target must preserve opened blocks and require a separate save");
        Console.WriteLine("target switch: old blocks and file path cleared");
        var sourcePath = Path.GetFullPath(Path.Combine(args[0], "protected-source.json"));
        File.WriteAllText(sourcePath, "original source");
        sourcePath = sourcePath.Replace('\\', '/');
        type.GetField("assetPath", flags).SetValue(detached, sourcePath);
        // The stub save dialog cancels: neither the source nor the current save path may change.
        if ((bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { false }) ||
            File.ReadAllText(sourcePath) != "original source" ||
            (string)type.GetField("assetPath", flags).GetValue(detached) != sourcePath)
            throw new Exception("cancelled draft save must preserve the other item's source");
        Console.WriteLine("draft save: cancellation preserves the original source and editor path");
        UnityEditor.EditorUtility.SaveFilePanelResult = sourcePath;
        try
        {
            if ((bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { false }) ||
                File.ReadAllText(sourcePath) != "original source")
                throw new Exception("draft save must reject the original source path");
        }
        finally { UnityEditor.EditorUtility.SaveFilePanelResult = null; }
        Console.WriteLine("draft save: original source path is rejected");
        Application.dataPath = Path.GetFullPath(Path.Combine(args[0], "Assets"));
        Directory.CreateDirectory(Application.dataPath);
        var draftPath = Path.GetFullPath(Path.Combine(args[0], "B-motion-" + Guid.NewGuid().ToString("N") + ".json")).Replace('\\', '/');
        detachedState.Json = "";
        UnityEditor.EditorUtility.SaveFilePanelResult = draftPath;
        try
        {
            if (!(bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { false }))
                throw new Exception("first draft save failed");
            UnityEditor.EditorUtility.SaveFilePanelResult = null;
            if ((bool)needsTargetCopy.Invoke(detached, new object[] { newTarget }) ||
                !(bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { false }))
                throw new Exception("a saved draft must be writable again without a new destination");
            UnityEditor.EditorUtility.SaveFilePanelResult = sourcePath;
            if ((bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { true }) ||
                File.ReadAllText(sourcePath) != "original source")
                throw new Exception("save-as must still protect the original after a draft save");
            if (!(bool)needsTargetCopy.Invoke(detached, new object[] { oldTarget }))
                throw new Exception("draft ownership must not carry to a different target");
        }
        finally { UnityEditor.EditorUtility.SaveFilePanelResult = null; }
        Console.WriteLine("draft save: repeat save succeeds, original remains protected, target ownership checked");
        var draftText = File.ReadAllText(draftPath);
        type.GetMethod("Replace", flags).Invoke(detached, new object[] { draftText, draftPath, draftText });
        type.GetField("editingTarget", flags).SetValue(detached, null);
        UnityEditor.EditorUtility.DialogChoice = 1;
        type.GetMethod("SelectEditingTarget", flags).Invoke(detached, new object[] { newTarget });
        if (type.GetField("editingTarget", flags).GetValue(detached) != null)
            throw new Exception("cancelled file-use choice changed the target");
        UnityEditor.EditorUtility.DialogChoice = 2;
        type.GetMethod("SelectEditingTarget", flags).Invoke(detached, new object[] { newTarget });
        if ((bool)needsTargetCopy.Invoke(detached, new object[] { newTarget }) ||
            !(bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { false }))
            throw new Exception("explicit edit must allow a reopened draft to save in place");
        var baseline = File.ReadAllText(draftPath);
        const string externalText = "{\"external\":\"keep\"}";
        File.WriteAllText(draftPath, externalText);
        UnityEditor.EditorUtility.DialogChoice = 1;
        if ((bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { false }) ||
            File.ReadAllText(draftPath) != externalText ||
            (string)type.GetField("savedFileText", flags).GetValue(detached) != baseline)
            throw new Exception("cancelled external-change conflict must preserve file and baseline");
        var anotherPath = Path.GetFullPath(Path.Combine(args[0], "conflict-" + Guid.NewGuid().ToString("N") + ".json")).Replace('\\', '/');
        UnityEditor.EditorUtility.DialogChoice = 0;
        UnityEditor.EditorUtility.SaveFilePanelResult = draftPath;
        if ((bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { false }) || File.ReadAllText(draftPath) != externalText)
            throw new Exception("save-as must reject choosing the conflicted source again");
        UnityEditor.EditorUtility.SaveFilePanelResult = anotherPath;
        if (!(bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { false }) ||
            File.ReadAllText(draftPath) != externalText || !File.Exists(anotherPath))
            throw new Exception("save-as must preserve the externally edited file");
        UnityEditor.EditorUtility.SaveFilePanelResult = null;
        File.WriteAllText(anotherPath, externalText);
        UnityEditor.EditorUtility.DialogChoice = 2;
        if (!(bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { false }) ||
            File.ReadAllText(anotherPath) == externalText)
            throw new Exception("explicit overwrite must save the current workspace");
        UnityEditor.EditorUtility.DialogChoice = 1;
        if (!(bool)type.GetMethod("Save", flags).Invoke(detached, new object[] { false }))
            throw new Exception("successful overwrite must refresh the external-change baseline");
        UnityEditor.EditorUtility.DialogChoice = 0;
        Console.WriteLine("file-use and conflicts: reopen/edit, cancel, save-as, overwrite and baseline refresh checked");
        const string code = "$.onStart(() => {});";
        type.GetField("result", flags).SetValue(detached, new Jcreatepp.Editor.Core.CoreHost.ConvertResult { Ok = true, Code = code });
        type.GetField("resultJson", flags).SetValue(detached, detachedState.Json == "" ? "{}" : detachedState.Json);
        type.GetField("convertPending", flags).SetValue(detached, false);
        var pairedJs = Path.ChangeExtension(anotherPath, ".js");
        File.WriteAllText(pairedJs, code);
        File.WriteAllText(anotherPath, externalText);
        UnityEditor.EditorUtility.DialogChoice = 1;
        type.GetMethod("WriteScript", flags).Invoke(detached, new object[] { false });
        if (File.ReadAllText(pairedJs) != code || File.ReadAllText(anotherPath) != externalText)
            throw new Exception("cancelled paired save modified JS or externally edited JSON");
        var copyJs = Path.GetFullPath(Path.Combine(args[0], "pair-conflict-" + Guid.NewGuid().ToString("N") + ".js")).Replace('\\', '/');
        UnityEditor.EditorUtility.DialogChoice = 0;
        UnityEditor.EditorUtility.SaveFilePanelResult = copyJs;
        type.GetMethod("WriteScript", flags).Invoke(detached, new object[] { false });
        if (!File.Exists(copyJs) || !File.Exists(Path.ChangeExtension(copyJs, ".json")) ||
            File.ReadAllText(anotherPath) != externalText)
            throw new Exception("paired save-as must write both files and preserve external JSON");
        UnityEditor.EditorUtility.SaveFilePanelResult = null;
        Console.WriteLine("paired conflicts: cancellation preserves both files; save-as writes a separate pair");
        foreach (var name in new[] { "Interact", "Toggle", "Sequence", "Conditional", "Cooldown", "Send", "Receive" })
        {
            var window = new BlockEditorWindow();
            var original = new BlockWorkspace();
            var catalog = new BlockCatalog();
            var layout = new BlockLayout(catalog, text => text.Length * 7f);
            type.GetField("catalog", flags).SetValue(window, catalog);
            type.GetField("layout", flags).SetValue(window, layout);
            type.GetField("ws", flags).SetValue(window, original);
            var kind = Enum.Parse(type.GetNestedType("TemplateKind", BindingFlags.NonPublic), name);
            type.GetMethod("EnsureExample", flags).Invoke(window, new object[] { name, kind, true });
            if (!ReferenceEquals(original, type.GetField("ws", flags).GetValue(window))) throw new Exception("preview changed workspace");
            var examples = (Dictionary<string, BlockWorkspace>)type.GetField("examples", flags).GetValue(window);
            File.WriteAllText(Path.Combine(args[0], name + "-preview.json"), examples[name].ToJson(false));
            var target = name == "Interact"
                ? type.GetMethod("AddInteractTemplate", flags).Invoke(window, new object[] { false, false })
                : type.GetMethod("AddTemplate", flags).Invoke(window, new object[] { kind, false });
            type.GetMethod("FillReady", flags).Invoke(window, new object[] { target, kind });
            File.WriteAllText(Path.Combine(args[0], name + "-insert.json"), original.ToJson(false));
            if (name == "Interact")
            {
                var eventBlock = (BlockNode)target;
                var first = eventBlock.Slot("DO").Block;
                if (first.Type != "jcreatepp_add_position" || eventBlock.Extra.Has("data"))
                    throw new Exception("ready Interact should contain a direct move");
                eventBlock.Extra["data"] = "editor-metadata";
                var reused = type.GetMethod("AddInteractTemplate", flags).Invoke(window, new object[] { false, false });
                type.GetMethod("FillReady", flags).Invoke(window, new object[] { reused, kind });
                if (!ReferenceEquals(reused, eventBlock) || original.Tops.Count != 1 ||
                    !ReferenceEquals(eventBlock.Slot("DO").Block, first) || first.Next.Type != "jcreatepp_add_position" ||
                    eventBlock.Extra.String("data", "") != "editor-metadata")
                    throw new Exception("adding Interact should append and preserve the existing event");
                type.GetMethod("EnsureExample", flags).Invoke(window, new object[] { "empty-interact", kind, false });
                var empty = examples["empty-interact"].Tops[0];
                var emptySlot = empty.Slot("DO");
                if ((emptySlot != null && emptySlot.Shown != null) || empty.Extra.String("data", "") != "jcreatepp.template.action")
                    throw new Exception("the empty Interact template should mark the event's empty action slot");
                File.WriteAllText(Path.Combine(args[0], "Interact-empty.json"), examples["empty-interact"].ToJson(false));
            }
        }
        Console.WriteLine("beginner templates: C# preview isolation and 14 workspaces checked");
    }
}
