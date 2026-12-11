/**
 * Jcreate++ — メインエントリポイント
 *
 * ── 処理フロー ──
 * 1. Blockly ワークスペースを生成
 * 2. カスタムブロックを登録
 * 3. リアルタイム警告を changeListener で実行
 * 4. ブロックが変わるたびにコード生成（読み込み直後にも 1 回）:
 *    a. workspaceToProgram() で IR (Program) に変換
 *    b. エラーがあればコードペインにエラー表示（生成中断）
 *    c. programToJS() で JS 文字列に変換
 * 5. JS保存（Unity用） / ブロック保存 / ブロックを開く
 */

import * as Blockly from 'blockly/core';
import * as libraryBlocks from 'blockly/blocks';
import * as Ja from 'blockly/msg/ja';
import { javascriptGenerator, Order } from 'blockly/javascript';
import { workspaceToProgram } from './generators/jcreatepp';
import { programToJS } from './codegen';
import { collectUnityRequirements, formatUnityRequirements } from './unityRequirements';
import { describeScriptSize, scriptByteLength } from './unitySetup';
import { CONTINUATION_TEMPLATE, inspectMotion, prepareMotionRepair, type MotionIssue } from './blocks/motionRepair';
import { overlappedClickEvent, placeRepairedFrame } from './blocks/eventOverlap';
import { applyMotionRepair, MOTION_REPAIR_EVENT } from './blocks/applyMotionRepair';
import { motionConflicts, validateWorkspace } from './validator';
import { save, load, saveToFile, loadFromFile } from './serialization';
import { toolbox } from './toolbox';
import { installDemoTooltips } from './demos/tooltip';
import type { Program } from './ir';
import type { Preview } from './preview/previewApp';
import type { StateSelection } from './preview/panel';
import type { PartsPanel } from './parts/panel';
import { previewProgramInfo } from './preview/programInfo';
import { blockVariableAccess } from './blocks/variableBlocks';
import './index.css';

// 言語設定
Blockly.setLocale(Ja);

// 基本ブロック（math_number等）を登録
Blockly.common.defineBlocks(libraryBlocks);

// カスタムブロックを登録
import { blocks } from './blocks/jcreatepp';
Blockly.common.defineBlocks(blocks);

// ジェネレータにダミーを登録（IRへ変換するため、JSの直接生成はしないが、定義がないとエラーになる）
const dummyGen = () => '';
const dummyValueGen = (): [string, number] => ['0', Order.ATOMIC];

// 全てのカスタムブロックに対してダミージェネレータを登録
Object.keys(blocks).forEach(type => {
  const def = (blocks as any)[type];
  if (def.output !== undefined) {
    javascriptGenerator.forBlock[type] = dummyValueGen;
  } else {
    javascriptGenerator.forBlock[type] = dummyGen;
  }
});

// ツールボックスのブロックに動きのデモを出すツールチップ
installDemoTooltips();

// DOM 要素の取得
const blocklyDiv = document.getElementById('blocklyDiv');
const codeEl = document.getElementById('generatedCode')?.querySelector('code');
const errorEl = document.getElementById('errorMessages');
const unityRequirementsEl = document.getElementById('unityRequirements');
const scriptSizeEl = document.getElementById('scriptSize');
const startHintEl = document.getElementById('startHint');
const scriptFileNameInput = document.getElementById('scriptFileName') as HTMLInputElement | null;
const workspaceFileNameInput = document.getElementById('workspaceFileName') as HTMLInputElement | null;
const btnDownloadJS = document.getElementById('btnDownloadJS');
const btnSave = document.getElementById('btnSave');
const btnLoad = document.getElementById('btnLoad');
const btnClear = document.getElementById('btnClear');

if (!blocklyDiv) {
  throw new Error("div with id 'blocklyDiv' not found");
}

// Blockly ワークスペースを生成
const ws = Blockly.inject(blocklyDiv, {
  toolbox,
  grid: {
    spacing: 20,
    length: 3,
    colour: '#2a2a4a',
    snap: true,
  },
  zoom: {
    controls: true,
    wheel: true,
    startScale: 1.0,
    maxScale: 3,
    minScale: 0.3,
    scaleSpeed: 1.2,
  },
  trashcan: true,
});

// ── コード生成 ──

let lastGeneratedCode = '';
let isGenerating = false; // 再入ガード

// ── 3D プレビュー（タブを初めて開いたときに読み込む） ──

let lastProgram: Program | null = null;
let previewReason = '';
let preview: Preview | null = null;
let previewLoading = false;
const codePane = document.getElementById('codePane');
const codeView = document.getElementById('codeView');
const previewView = document.getElementById('previewView');
const tabCode = document.getElementById('tabCode');
const tabPreview = document.getElementById('tabPreview');

function updatePreview() {
  if (!preview) return;
  // The preview runs a trace build; the code shown / downloaded above is never traced.
  preview.setCode(lastProgram ? programToJS(lastProgram, { trace: true }) : null, previewReason);
  preview.setProgramInfo(previewProgramInfo(lastProgram));
}

function highlightBlocks(ids: string[]) {
  try {
    ws.highlightBlock(null);
    for (const id of ids) {
      if (ws.getBlockById(id)) ws.highlightBlock(id, true);
    }
  } catch (err) {
    console.error('highlightBlocks error:', err);
  }
}

// Blocks that use the state card selected in the preview (outline only; independent of the
// "running" highlight above, so playback never clears it). Writers and readers look different.
let usesSelection: StateSelection | null = null;
const USE_CLASSES = ['jppWrites', 'jppReads'];

function markStateUses() {
  try {
    for (const b of ws.getAllBlocks(false)) {
      for (const c of USE_CLASSES) b.removeClass(c);
    }
    const sel = usesSelection;
    if (!sel) return;
    if (sel.kind === 'sequence') {
      if (sel.blockId) (ws.getBlockById(sel.blockId) as Blockly.BlockSvg | null)?.addClass('jppWrites');
      return;
    }
    for (const b of ws.getAllBlocks(false)) {
      const access = blockVariableAccess(b.type, (name) => b.getFieldValue(name));
      if (!access || access.kind !== sel.kind || access.name !== sel.name) continue;
      b.addClass(access.write ? 'jppWrites' : 'jppReads');
    }
  } catch (err) {
    console.error('markStateUses error:', err);
  }
}
ws.addChangeListener((e: Blockly.Events.Abstract) => {
  if (!e.isUiEvent && usesSelection) markStateUses();
});

/** Opens a toolbox category whose name starts with the given text. */
function openToolboxCategory(prefix: string) {
  const toolbox = ws.getToolbox() as Blockly.Toolbox | null;
  const item = toolbox?.getToolboxItems().find((i) => (i as Blockly.ToolboxCategory).getName?.().startsWith(prefix));
  if (toolbox && item) toolbox.setSelectedItem(item as Blockly.ISelectableToolboxItem);
}

// "3D を大きく": the preview pane takes the room of the block area (down to its minimum width).
const BIG_KEY = 'jcreatepp-preview-big';
function readBig(): boolean {
  try {
    return window.localStorage?.getItem(BIG_KEY) === '1';
  } catch {
    return false;
  }
}
function setBigPane(big: boolean) {
  codePane?.classList.toggle('pvBigPane', big);
  try {
    window.localStorage?.setItem(BIG_KEY, big ? '1' : '0');
  } catch {
    // Not remembered; works for this page.
  }
  Blockly.svgResize(ws);
}

let partsPanel: PartsPanel | null = null;

let currentTab: 'code' | 'preview' = 'code';
let blockEdit: typeof import('./preview/blockEdit') | null = null;

// Last block selected in Blockly. Kept while focus moves to the 3D view (Blockly deselects on
// focus loss), so the gizmo stays after a drag; replaced when another block is selected.
let editBlockId: string | null = null;

/** Forgets the edited block (workspace cleared / replaced: block ids may be reused by a loaded file). */
function resetEditTarget() {
  editBlockId = null;
  preview?.setEditTarget(null);
}

/** Tells the preview which selected block (if any) its 3D gizmo should edit. */
function updateEditTarget() {
  if (!preview || !blockEdit) return;
  const selected = Blockly.getSelected();
  if (selected instanceof Blockly.BlockSvg) editBlockId = selected.id;
  const block = editBlockId ? ws.getBlockById(editBlockId) : null;
  preview.setEditTarget(blockEdit.getEditTarget(block));
}

// Selection is a UI event, so it needs its own listener (the main one skips UI events).
ws.addChangeListener(() => updateEditTarget());

async function showTab(tab: 'code' | 'preview') {
  currentTab = tab;
  const isPreview = tab === 'preview';
  if (codeView) codeView.hidden = isPreview;
  if (previewView) previewView.hidden = !isPreview;
  tabCode?.setAttribute('aria-selected', String(!isPreview));
  tabPreview?.setAttribute('aria-selected', String(isPreview));
  codePane?.classList.toggle('previewMode', isPreview);
  codePane?.classList.toggle('pvBigPane', isPreview && readBig());
  Blockly.svgResize(ws);

  if (isPreview && !preview && !previewLoading && previewView) {
    previewLoading = true;
    // Skeleton while three.js loads: the shapes of the 3D view, events and tabs (no animation).
    previewView.innerHTML = '<div class="pvSkeleton"><div class="pvSkelView"></div><div class="pvSkelRow"></div><div class="pvSkelRow"></div><div class="pvSkelPanel"></div></div>';
    try {
      const { createPreview } = await import('./preview/previewApp');
      preview = createPreview(previewView, {
        onActiveBlocks: highlightBlocks,
        onEdit: (blockId, values) => {
          // Writes the numbers as one undo step; the change listener then regenerates the preview.
          if (!blockEdit?.applyEdit(ws, blockId, values)) console.warn('3D edit was not applied:', blockId);
        },
        onSelectState: (selection) => {
          usesSelection = selection;
          markStateUses();
        },
        onShowBlocks: (category) => openToolboxCategory(category === 'variables' ? '変数' : 'イベント'),
        onBigChange: setBigPane,
        big: readBig(),
      });
      blockEdit = await import('./preview/blockEdit');
      const { createPartsPanel } = await import('./parts/panel');
      const p = preview;
      partsPanel = createPartsPanel(p.partsHost, ws, () => p.isPartsVisible());
      updateEditTarget();
      // After a page load nothing has been generated yet; generate so the preview has a program.
      generateCode();
      updatePreview();
    } catch (err) {
      console.error('preview load error:', err);
      // Do not leave a half-built preview running on a replaced DOM; opening the tab again retries.
      preview?.setVisible(false);
      preview = null;
      partsPanel = null;
      previewView.textContent = '3Dプレビューを読み込めませんでした: ' + (err as Error).message;
    } finally {
      previewLoading = false;
    }
  }
  // The tab may have changed while the preview module was loading.
  preview?.setVisible(currentTab === 'preview');
  if (currentTab === 'preview') partsPanel?.shown();
}

/** The toolbox "部品" entry: open the preview's parts tab. */
async function openParts() {
  (ws.getToolbox() as Blockly.Toolbox | null)?.clearSelection();
  await showTab('preview');
  preview?.showTab('parts');
}
ws.registerButtonCallback('jppOpenParts', () => void openParts());

tabCode?.addEventListener('click', () => void showTab('code'));
tabPreview?.addEventListener('click', () => void showTab('preview'));

function normalizeDownloadFilename(input: string | null, fallbackBaseName: string, extension: string): string {
  const raw = (input ?? '').trim();
  if (!raw) return `${fallbackBaseName}${extension}`;

  const withoutExtension = raw.replace(new RegExp(`${extension.replace('.', '\\.')}$`, 'i'), '');
  const safeBaseName = withoutExtension
    .replace(/[\\/:*?"<>|]/g, '_')
    .replace(/\s+/g, '_')
    .replace(/^\.+/, '')
    .slice(0, 80);

  return `${safeBaseName || fallbackBaseName}${extension}`;
}

function downloadTextFile(content: string, filename: string, type: string) {
  const blob = new Blob([content], { type });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = filename;
  document.body.appendChild(a);
  a.click();
  // 即座に削除すると Firefox などでダウンロードが不安定になる場合がある
  setTimeout(() => {
    document.body.removeChild(a);
    URL.revokeObjectURL(url);
  }, 100);
}

/** 生成コードの大きさ（クラフトアイテムの上限との比較）を表示する */
function showScriptSize(code: string) {
  if (!scriptSizeEl) return;
  const size = describeScriptSize(scriptByteLength(code));
  scriptSizeEl.textContent = size.text;
  scriptSizeEl.classList.toggle('over', size.overCraftItemLimit);
  scriptSizeEl.style.display = 'block';
}

function hideScriptSize() {
  if (!scriptSizeEl) return;
  scriptSizeEl.textContent = '';
  scriptSizeEl.style.display = 'none';
}

/** 出力ペインをクリアする */
function clearOutputPane() {
  if (codeEl) {
    codeEl.textContent = '// ブロックを置くと、ここにコードが出ます';
  }
  if (startHintEl) startHintEl.hidden = false;
  if (errorEl) {
    errorEl.textContent = '';
    errorEl.style.display = 'none';
  }
  if (unityRequirementsEl) {
    unityRequirementsEl.textContent = '';
    unityRequirementsEl.style.display = 'none';
  }
  hideScriptSize();
  lastGeneratedCode = '';
  lastProgram = null;
  previewReason = 'ブロックを配置するとプレビューできます';
  updatePreview();
}


const motionAssist = document.getElementById('motionAssist')!;
let motionNotice = '';
let motionSnapshot = '';
let motionInspection: ReturnType<typeof inspectMotion>;
let motionConflictIssues: MotionIssue[] = [];
let overlap: { clickId: string; frameId: string; snapshot: string; start: ReturnType<typeof prepareMotionRepair>; toggle: ReturnType<typeof prepareMotionRepair> } | null = null;
let overlapDrag: { id: string; move?: Blockly.Events.BlockMove } | null = null;

function inspectOverlap(clickId: string, frameId: string) {
  return {
    clickId, frameId, snapshot: JSON.stringify(Blockly.serialization.workspaces.save(ws)),
    start: prepareMotionRepair(ws, frameId, 'start', clickId),
    toggle: prepareMotionRepair(ws, frameId, 'toggle', clickId),
  };
}

function motionIssueRow(issue: MotionIssue): HTMLElement {
  const row = document.createElement('div');
  const message = document.createElement('p');
  message.textContent = issue.reason;
  const show = document.createElement('button');
  show.textContent = '関連ブロックを見る';
  show.addEventListener('click', () => ws.centerOnBlock(issue.id));
  row.append(message, show);
  return row;
}

function drawMotionAssist() {
  const snapshot = JSON.stringify(Blockly.serialization.workspaces.save(ws));
  if (motionSnapshot !== snapshot) {
    motionInspection = inspectMotion(ws);
    motionConflictIssues = motionConflicts(ws).map(conflict => ({ id: conflict.block.id, reason: conflict.message }));
    motionSnapshot = snapshot;
  }
  const { suggestions, issues } = motionInspection;
  motionAssist.replaceChildren();
  const emptyGuard = ws.getAllBlocks(false).find(b => b.isEnabled() && b.data === CONTINUATION_TEMPLATE && !b.getInputTargetBlock('DO'));
  const conflicts = overlap ? [] : motionConflictIssues;
  motionAssist.hidden = !suggestions.length && !issues.length && !conflicts.length && !motionNotice && !overlap && !emptyGuard;
  if (overlap) {
    const candidate = overlap;
    const triggerType = ws.getBlockById(candidate.clickId)?.type;
    const isClick = triggerType === 'jcreatepp_on_interact';
    const heading = document.createElement('strong');
    heading.textContent = isClick ? 'クリックをきっかけに動き始めますか？' : 'このイベントをきっかけに動き始めますか？';
    const hint = document.createElement('p');
    hint.textContent = isClick ? '組み替えると、この動きはクリックするまで止まっています。' : '組み替えると、イベントが起きるまで動きは止まっています。';
    motionAssist.append(heading, hint);
    for (const mode of ['start', 'toggle'] as const) {
      if (mode === 'toggle' && triggerType === 'jcreatepp_on_start') continue;
      const plan = candidate[mode];
      if (!plan.ok) {
        if (mode === 'start' || candidate.start.ok || candidate.start.error !== plan.error || candidate.start.blockId !== plan.blockId)
          motionAssist.append(motionIssueRow({
            id: plan.blockId && ws.getBlockById(plan.blockId) ? plan.blockId : candidate.frameId,
            reason: plan.error,
          }));
        continue;
      }
      const button = document.createElement('button');
      button.textContent = isClick ? (mode === 'start' ? 'クリックで開始（おすすめ）' : 'クリックで開始・停止') : (mode === 'start' ? 'イベントで開始（おすすめ）' : 'イベントで開始・停止');
      button.addEventListener('click', () => {
        overlap = null;
        try {
          applyMotionRepair(ws, plan.before, plan.after, () => {
            if (plan.guardId) placeRepairedFrame(ws, plan.guardId, candidate.frameId, candidate.clickId);
          });
          if (plan.guardId) ws.centerOnBlock(plan.guardId);
        } catch {
          motionNotice = 'ブロックが変わったため、もう一度重ねて提案を表示してください。';
        }
        drawMotionAssist();
      });
      motionAssist.append(button);
    }
    const separate = document.createElement('button');
    const duplicateFrames = ws.getTopBlocks(false).filter(b => b.type === 'jcreatepp_on_update').length > 1;
    separate.textContent = duplicateFrames ? '提案を閉じる' : '別々のイベントとして使う';
    separate.addEventListener('click', () => {
      overlap = null;
      motionNotice = duplicateFrames
        ? '書き出すには、毎フレームを1つにまとめてください。'
        : '別々のイベントとして残しました。';
      drawMotionAssist();
    });
    motionAssist.append(separate);
  }
  if (emptyGuard) motionAssist.append(motionIssueRow({ id: emptyGuard.id, reason: 'もしフラグがオンなら、の中に続けたい動作を置いてください。' }));
  for (const conflict of conflicts) motionAssist.append(motionIssueRow(conflict));
  if (motionNotice) {
    const status = document.createElement('p');
    status.setAttribute('role', 'status');
    status.textContent = motionNotice;
    motionAssist.append(status);
  }
  if (!suggestions.length && !issues.length) return;

  const title = document.createElement('strong');
  title.textContent = 'イベントの後も動かし続けますか？';
  const hint = document.createElement('p');
  hint.textContent = '続く動きを毎フレームにまとめます。条件の判定やほかの動作は元のイベントで行います。';
  hint.hidden = suggestions.length === 0;
  motionAssist.append(title, hint);
  for (const suggestion of suggestions) {
    const row = document.createElement('div');
    row.className = 'motionChoice';
    const label = document.createElement('strong');
    label.textContent = suggestion.label;
    row.append(label);
    const show = document.createElement('button');
    show.textContent = 'ブロックを見る';
    show.addEventListener('click', () => ws.centerOnBlock(suggestion.id));
    const triggerType = ws.getBlockById(suggestion.id)?.getRootBlock().type;
    for (const [mode, caption] of [['start', 'クリックで開始（おすすめ）'], ['toggle', 'クリックで開始・停止']] as const) {
      if (mode === 'toggle' && triggerType === 'jcreatepp_on_start') continue;
      const issue = suggestion[mode];
      if (issue) {
        if (mode === 'start' || !suggestion.start || suggestion.start.reason !== issue.reason || suggestion.start.id !== issue.id)
          row.append(motionIssueRow(issue));
        continue;
      }
      const button = document.createElement('button');
      button.textContent = triggerType === 'jcreatepp_on_interact' ? caption : (mode === 'start' ? 'イベントで開始（おすすめ）' : 'イベントで開始・停止');
      button.addEventListener('click', () => {
        if (JSON.stringify(Blockly.serialization.workspaces.save(ws)) !== snapshot) {
          motionNotice = 'ブロックが変わったため、提案を更新しました。';
        } else {
          const repaired = prepareMotionRepair(ws, suggestion.id, mode);
          if (!repaired.ok) motionNotice = repaired.error;
          else {
            try {
              applyMotionRepair(ws, repaired.before, repaired.after);
              motionNotice = mode === 'start'
                ? 'イベントで動作をオンにし、オンの間は毎フレーム動くように組み替えました。'
                : 'イベントで動作をオン・オフに切り替え、オンの間は毎フレーム動くように組み替えました。';
            } catch {
              motionNotice = '組み替えを適用できませんでした。';
            }
          }
        }
        drawMotionAssist();
      });
      row.append(button);
    }
    row.append(show);
    motionAssist.append(row);
  }
  if (issues.length && suggestions.length) {
    const remaining = document.createElement('p');
    remaining.textContent = '適用後も確認が必要な動きがあります。';
    motionAssist.append(remaining);
  }
  for (const issue of issues) motionAssist.append(motionIssueRow(issue));
}

const generateCode = () => {
  // 再入防止
  if (isGenerating) return;
  isGenerating = true;

  try {
    // ワークスペースが空の場合は即座にクリアして返す
    drawMotionAssist();
    const topBlocks = ws.getTopBlocks(false);
    if (topBlocks.length === 0) {
      clearOutputPane();
      return;
    }

    if (startHintEl) startHintEl.hidden = true;

    // 1. ブロック → IR 変換（エラー検出含む）
    const result = workspaceToProgram(ws as Blockly.Workspace, javascriptGenerator as any);
    lastProgram = result.errors.length > 0 ? null : result.program;
    previewReason = result.errors.length > 0 ? 'エラーがあるためプレビューできません（「生成コード」タブを確認してください）' : '';
    updatePreview();

    // 2. エラーがあれば表示して中断
    if (result.errors.length > 0) {
      if (errorEl) {
        errorEl.textContent = result.errors.join('\n');
        errorEl.style.display = 'block';
      }
      if (codeEl) {
        codeEl.textContent = '// エラーがあるため生成できません';
      }
      if (unityRequirementsEl) {
        unityRequirementsEl.textContent = '';
        unityRequirementsEl.style.display = 'none';
      }
      hideScriptSize();
      lastGeneratedCode = '';
      return;
    }

    // エラーなし → エラー表示をクリア
    if (errorEl) {
      errorEl.textContent = '';
      errorEl.style.display = 'none';
    }

    // 3. IR → JS 変換
    const code = programToJS(result.program);
    lastGeneratedCode = code;

    const requirementText = formatUnityRequirements(collectUnityRequirements(result.program));
    if (unityRequirementsEl) {
      unityRequirementsEl.textContent = requirementText;
      unityRequirementsEl.style.display = requirementText ? 'block' : 'none';
    }

    if (codeEl) {
      codeEl.textContent = code;
    }
    showScriptSize(code);
  } catch (err) {
    console.error('generateCode error:', err);
    hideScriptSize();
    if (codeEl) {
      codeEl.textContent = '// 内部エラーが発生しました。コンソールを確認してください。';
    }
    lastGeneratedCode = '';
  } finally {
    isGenerating = false;
  }
};

// ── ボタンイベント ──

// JS保存ボタン: 生成された JavaScript コードを .js ファイルとしてダウンロードする
btnDownloadJS?.addEventListener('click', () => {
  console.log('[btnDownloadJS] clicked');
  try {
    // 保存時に最新のコードを再生成
    generateCode();

    if (!lastGeneratedCode) {
      alert('生成できるコードがありません。\nブロックを置いてから「JS保存（Unity用）」を押してください。');
      return;
    }

    const filename = normalizeDownloadFilename(scriptFileNameInput?.value ?? '', 'jcreateplus_script', '.js');
    if (scriptFileNameInput) scriptFileNameInput.value = filename;

    downloadTextFile(lastGeneratedCode, filename, 'application/javascript; charset=utf-8');
    console.log(`[btnDownloadJS] download triggered: ${filename}`);
  } catch (e) {
    console.error('[btnDownloadJS] failed:', e);
    alert('JS保存に失敗しました: ' + (e as Error).message);
  }
});

// ブロック保存ボタン: Blockly ワークスペースの JSON データをダウンロードする
btnSave?.addEventListener('click', () => {
  console.log('[btnSave] clicked');
  try {
    const filename = normalizeDownloadFilename(workspaceFileNameInput?.value ?? '', 'jcreateplus_workspace', '.json');
    if (workspaceFileNameInput) workspaceFileNameInput.value = filename;

    saveToFile(ws, filename);
    console.log(`[btnSave] download triggered: ${filename}`);
  } catch (e) {
    console.error('[btnSave] failed:', e);
    alert('ブロック保存に失敗しました: ' + (e as Error).message);
  }
});

// ブロックを開くボタン
btnLoad?.addEventListener('click', () => {
  console.log('[btnLoad] clicked');
  try {
    // 読み込みはイベントを止めて行うので、読めたら自動保存・警告・コード生成をここで動かす
    loadFromFile(ws, () => {
      resetEditTarget();
      try {
        save(ws);
      } catch (err) {
        console.error('[btnLoad] save error:', err);
      }
      validateWorkspace(ws);
      generateCode();
    });
  } catch (e) {
    console.error('[btnLoad] failed:', e);
    alert('ブロックを開けませんでした: ' + (e as Error).message);
  }
});

// すべてクリアボタン
btnClear?.addEventListener('click', () => {
  console.log('[btnClear] clicked');
  if (!confirm('ワークスペースのブロックをすべて消去しますか？\n（画面外の見えないブロックも削除されます）')) {
    return;
  }

  try {
    // イベントを一時的に無効化してクリア（ChangeListener の再入を防ぐ）
    Blockly.Events.disable();
    ws.clear();
    Blockly.Events.enable();

    // localStorage の保存データも消す
    try {
      window.localStorage?.removeItem('jcreatepp-workspace');
    } catch (_) {
      // localStorage アクセスに失敗しても無視
    }

    // 出力ペインをリセット
    clearOutputPane();
    resetEditTarget();
    console.log('[btnClear] workspace cleared');
  } catch (e) {
    // 万が一エラーが出ても Events は必ず有効に戻す
    Blockly.Events.enable();
    console.error('[btnClear] failed:', e);
    alert('クリアに失敗しました: ' + (e as Error).message);
  }
});

// デバッグ・テスト用にグローバルに公開
(window as any).Blockly = Blockly;
(window as any).workspace = ws;
(window as any).generateCode = generateCode;

// localStorage から復元
if (ws) {
  load(ws);

  ws.addChangeListener((e: Blockly.Events.Abstract) => {
    if (e.type === Blockly.Events.BLOCK_DRAG) {
      const drag = e as Blockly.Events.BlockDrag;
      if (drag.isStart) {
        overlap = null;
        overlapDrag = drag.blockId ? { id: drag.blockId } : null;
        drawMotionAssist();
      } else {
        const ended = overlapDrag;
        if (!ended || drag.blockId !== ended.id) return;
        // Blockly can omit BLOCK_MOVE when a drag ends at its original location.
        // Wait for any move in this batch, otherwise use the final rendered location.
        queueMicrotask(() => {
          if (overlapDrag !== ended) return;
          overlapDrag = null;
          const block = ws.getBlockById(ended.id);
          if (!block || ended.move?.newParentId) return;
          const drop = ended.move?.newCoordinate ?? block.getRelativeToSurfaceXY();
          const clickId = overlappedClickEvent(ws, ended.id, drop);
          if (clickId) overlap = inspectOverlap(clickId, ended.id);
          drawMotionAssist();
        });
      }
      return;
    }
    if (e.type !== Blockly.Events.BLOCK_MOVE) return;
    const move = e as Blockly.Events.BlockMove;
    if (overlapDrag && move.blockId === overlapDrag.id && move.reason?.includes('drag')) overlapDrag.move = move;
  });

  // ワークスペース変更時: 自動保存 + リアルタイム警告 + コード生成
  ws.addChangeListener((e: Blockly.Events.Abstract) => {
    if (e.isUiEvent) return;
    if (overlap && JSON.stringify(Blockly.serialization.workspaces.save(ws)) !== overlap.snapshot) {
      const reasons = e.type === Blockly.Events.BLOCK_MOVE ? (e as Blockly.Events.BlockMove).reason : undefined;
      overlap = reasons?.length && reasons.every(reason => reason === 'snap' || reason === 'bump')
        ? inspectOverlap(overlap.clickId, overlap.frameId) : null;
    }
    if (e.type !== MOTION_REPAIR_EVENT || !e.recordUndo) motionNotice = '';
    try {
      save(ws);
    } catch (err) {
      console.error('ChangeListener save error:', err);
    }
    try {
      validateWorkspace(ws);
    } catch (err) {
      console.error('ChangeListener validate error:', err);
    }
    try {
      generateCode();
    } catch (err) {
      console.error('ChangeListener generateCode error:', err);
    }
  });

  // 初回の警告チェック
  try {
    validateWorkspace(ws);
  } catch (err) {
    console.error('Initial validateWorkspace error:', err);
  }

  // 保存していたブロックのコードを、開いた直後から表示する
  try {
    generateCode();
  } catch (err) {
    console.error('Initial generateCode error:', err);
  }
}
