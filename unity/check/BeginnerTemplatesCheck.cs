using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Jcreatepp.Editor.Blocks;
using UnityEngine;

// Runs against Unity stubs; generated JSON is then converted by the actual block core in Node.
class BeginnerTemplatesCheck
{
    static void Main(string[] args)
    {
        Directory.CreateDirectory(args[0]);
        var type = typeof(BlockEditorWindow);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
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
        var draftPath = Path.GetFullPath(Path.Combine(args[0], "B-motion.json")).Replace('\\', '/');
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
            var target = type.GetMethod("AddTemplate", flags).Invoke(window, new object[] { kind, false });
            type.GetMethod("FillReady", flags).Invoke(window, new object[] { target, kind });
            File.WriteAllText(Path.Combine(args[0], name + "-insert.json"), original.ToJson(false));
        }
        Console.WriteLine("beginner templates: C# preview isolation and 14 workspaces checked");
    }
}
