import * as Blockly from 'blockly/core';
import { javascriptGenerator } from 'blockly/javascript';
import { eventLabel, isContextAllowed, isEventBlock, UNIQUE_EVENT_BLOCK_TYPES, type EventContext } from './context';
import { blockLabel, placementCode } from './placement';
import { workspaceToProgram } from '../generators/jcreatepp';
import { usedNames } from '../parts/insert';
import { motionConflicts } from '../validator';

const startEvent = 'jcreatepp_on_start';
const update = 'jcreatepp_on_update';
export function isMotionTrigger(type: string): type is Exclude<EventContext, typeof update> {
  return isEventBlock(type) && type !== update;
}
const supported = new Set(['jcreatepp_continuous_rotation', 'jcreatepp_oscillate']);
export type MotionMode = 'start' | 'toggle';
export type MotionIssue = { id: string; reason: string };
export type MotionSuggestion = {
  id: string; label: string;
  start: MotionIssue | null; toggle: MotionIssue | null;
};
type MotionRun = Blockly.Block[];
type Scan = { runs: MotionRun[]; issues: MotionIssue[] };
type State = ReturnType<typeof Blockly.serialization.workspaces.save>;
type Repair = { ok: true; before: State; after: State; guardId?: string } | { ok: false; error: string; blockId?: string };

function safeInputs(block: Blockly.Block, eventType: EventContext): boolean {
  return block.inputList.every(input => {
    const value = input.connection?.targetBlock();
    return !value || (value.isEnabled() && isContextAllowed(value.type, eventType) &&
      isContextAllowed(value.type, update) && safeInputs(value, eventType));
  });
}

function duplicateEvent(tops: Blockly.Block[], eventType: EventContext, id: string) {
  return UNIQUE_EVENT_BLOCK_TYPES.includes(eventType) && tops.find(b => b.type === eventType && b.id !== id);
}

function scan(ws: Blockly.Workspace, trigger: Blockly.Block): Scan {
  const runs: MotionRun[] = [];
  const issues: MotionIssue[] = [];
  const eventType = trigger.type;
  if (!isMotionTrigger(eventType) || !trigger.isEnabled()) return { runs, issues };
  const tops = ws.getTopBlocks(false);
  const updates = tops.filter(b => b.type === update);
  const eligible = new Set<string>();
  const blocked = duplicateEvent(tops, eventType, trigger.id) || updates.length > 1 || updates.some(b => !b.isEnabled());

  function visit(container: Blockly.Block, allowTrueIf: boolean, context: EventContext) {
    let run: MotionRun = [];
    for (let b = container.getInputTargetBlock('DO'); b; b = b.getNextBlock()) {
      if (b.isEnabled() && supported.has(b.type) && !b.data && safeInputs(b, context)) {
        if (!run.length) runs.push(run);
        run.push(b);
        eligible.add(b.id);
      } else {
        run = [];
        const condition = b.getInputTargetBlock('CONDITION');
        if (allowTrueIf && b.isEnabled() && b.type === 'jcreatepp_if' &&
            condition?.isEnabled() && condition.type === 'jcreatepp_bool_literal' &&
            condition.getFieldValue('VALUE') === 'true') visit(b, false, context);
      }
    }
  }

  if (!blocked) visit(trigger, true, eventType);
  for (const b of trigger.getDescendants(false)) {
    if (!b.isEnabled() || b.getInheritedDisabled() || eligible.has(b.id) ||
        placementCode(b.type) !== 'every-frame-only') continue;
    let reason: string;
    if (blocked) {
      reason = 'イベントと毎フレームのブロックを確認してください。毎フレームは有効なものを1つまでにすると提案を使えます。';
    } else if (!supported.has(b.type)) {
      reason = 'この動作は毎フレームで使います。イベントでフラグをオンにし、毎フレームでフラグを確認してください。';
    } else if (!safeInputs(b, eventType)) {
      reason = 'この動作の入力をそのまま毎フレームへ移せません。入力のブロックを確認してください。';
    } else {
      reason = 'この条件や手順は元のイベントに残す必要があります。動かし始める場所でフラグをオンにし、毎フレームでそのフラグを確認する構成を検討してください。';
    }
    issues.push({ id: b.id, reason });
  }
  return { runs, issues };
}

export function inspectMotion(ws: Blockly.Workspace): { suggestions: MotionSuggestion[]; issues: MotionIssue[] } {
  const suggestions: MotionSuggestion[] = [];
  const issues: MotionIssue[] = [];
  for (const event of ws.getTopBlocks(false).filter(b => isMotionTrigger(b.type))) {
    const { runs, issues: eventIssues } = scan(ws, event);
    issues.push(...eventIssues);
    if (!runs.length) continue;
    const id = runs[0][0].id;
    const check = (mode: MotionMode): MotionIssue | null => {
      const repair = prepareMotionRepair(ws, id, mode);
      return repair.ok ? null : { id: repair.blockId ?? id, reason: repair.error };
    };
    const trigger = event.type === 'jcreatepp_on_receive'
      ? `メッセージ「${event.getFieldValue('MESSAGE')}」を受信` : eventLabel(event.type);
    const actions = runs.flat().map(b => blockLabel(b.type)).join('・');
    suggestions.push({ id, label: `${trigger} → ${actions}`, start: check('start'), toggle: event.type === startEvent ? null : check('toggle') });
  }
  return { suggestions, issues };
}

function rewrite(ws: Blockly.Workspace, run: MotionRun, mode: MotionMode): void {
  const first = run[0];
  const last = run[run.length - 1];
  const previous = first.previousConnection!.targetConnection!;
  const next = last.nextConnection!.targetConnection;
  first.previousConnection!.disconnect();
  if (next) last.nextConnection!.disconnect();

  const { flag, condition } = motionGate(ws, mode);
  previous.connect(flag.previousConnection!);
  if (next) flag.nextConnection!.connect(next);

  let frame = ws.getTopBlocks(false).find(b => b.type === update);
  if (!frame) {
    const bottom = Math.max(0, ...ws.getTopBlocks(false).map(b => b.getRelativeToSurfaceXY().y +
      (b instanceof Blockly.BlockSvg ? b.getHeightWidth().height : 160)));
    frame = ws.newBlock(update);
    frame.moveBy(40, bottom + 40);
  }
  condition.getInput('DO')!.connection!.connect(first.previousConnection!);
  appendAction(frame, condition);
}

function motionGate(ws: Blockly.Workspace, mode: MotionMode) {
  const taken = usedNames(ws).get('bool') ?? new Set<string>();
  const baseName = '動作中';
  let name = baseName;
  for (let suffix = 2; taken.has(name); suffix++) name = baseName + suffix;
  const flag = ws.newBlock('jcreatepp_set_flag');
  flag.setFieldValue(name, 'FLAG_NAME');
  flag.setFieldValue(mode === 'start' ? 'true' : 'toggle', 'OPERATION');
  const condition = ws.newBlock('jcreatepp_if');
  const read = ws.newBlock('jcreatepp_flag');
  read.setFieldValue(name, 'FLAG_NAME');
  condition.getInput('CONDITION')!.connection!.connect(read.outputConnection!);
  return { flag, condition };
}

function appendAction(event: Blockly.Block, action: Blockly.Block): void {
  let tail = event.getInput('DO')!.connection!;
  for (let b = tail.targetBlock(); b; b = b.getNextBlock()) tail = b.nextConnection!;
  tail.connect(action.previousConnection!);
}

export const CONTINUATION_TEMPLATE = 'jcreatepp.template.continuation';

function eventPair(ws: Blockly.Workspace, clickId: string, frameId: string) {
  const tops = ws.getTopBlocks(false);
  const frames = tops.filter(b => b.type === update);
  const source = frames.find(b => b.id === frameId);
  const click = tops.find(b => b.id === clickId);
  const fail = (error: string, blockId: string) => ({ ok: false as const, error, blockId });
  if (!source || !click || !isMotionTrigger(click.type))
    return fail('対象のイベントを確認できませんでした。もう一度重ねてください。', source ? clickId : frameId);
  const duplicate = duplicateEvent(tops, click.type, click.id);
  if (duplicate)
    return fail('同じ種類のイベントが複数あります。使うイベントを確認してください。', duplicate.id);
  if (!click.isEnabled())
    return fail('イベントが無効です。有効にしてから重ねてください。', clickId);
  if (frames.length > 2)
    return fail('毎フレームが3つ以上あります。残すイベントと、そこにまとめるイベントを確認してください。', frames.find(b => b !== source)!.id);
  const disabled = frames.find(b => !b.isEnabled());
  if (disabled)
    return fail('無効な毎フレームがあります。有効にするか、動作をどこにまとめるか確認してください。', disabled.id);
  // Preserve any event-level metadata. Removing an annotated duplicate could lose draft information.
  const dest = frames.find(b => b !== source);
  if (dest && (source.data || source.getCommentText()))
    return fail('重ねた毎フレームにメモなどの情報があります。残すイベントにその情報を移してから重ねてください。', source.id);
  const action = source.getInputTargetBlock('DO');
  if (dest && action && !action.isEnabled())
    return fail('重ねた毎フレームの先頭の動作が無効です。残す動作を確認してください。', action.id);
  return { ok: true as const, click, source, dest, action };
}

function rewriteEvent(ws: Blockly.Workspace, pair: Extract<ReturnType<typeof eventPair>, { ok: true }>, mode: MotionMode,
  separateX?: number) {
  const { click, source, dest, action } = pair;
  const { flag, condition } = motionGate(ws, mode);
  appendAction(click, flag);
  if (action) {
    source.getInput('DO')!.connection!.disconnect();
    condition.getInput('DO')!.connection!.connect(action.previousConnection!);
  } else {
    condition.data = CONTINUATION_TEMPLATE;
  }
  appendAction(dest ?? source, condition);
  if (dest) source.dispose(false);
  else {
    const at = source.getRelativeToSurfaceXY();
    const right = Math.max(...ws.getTopBlocks(false).filter(b => b !== source).map(b => b.getRelativeToSurfaceXY().x));
    const x = separateX !== undefined && Number.isFinite(separateX) ? separateX : right + 440;
    source.moveBy(x - at.x, click.getRelativeToSurfaceXY().y - at.y);
  }
  return condition.id;
}

export function prepareMotionRepair(ws: Blockly.Workspace, id: string, mode: MotionMode,
  clickId?: string, separateX?: number): Repair {
  if (mode !== 'start' && mode !== 'toggle') return { ok: false, error: '修正方法を選び直してください。' };
  const before = Blockly.serialization.workspaces.save(ws);
  const scratch = new Blockly.Workspace();
  Blockly.Events.disable();
  try {
    Blockly.serialization.workspaces.load(before, scratch);
    const pair = clickId ? eventPair(scratch, clickId, id) : null;
    if (pair && !pair.ok) return pair;
    const event = pair?.click ?? scratch.getBlockById(id)?.getRootBlock();
    if (mode === 'toggle' && event?.type === startEvent)
      return { ok: false, error: '開始時は一度だけ実行されます。「イベントで開始」を選んでください。', blockId: event.id };
    const runs = pair || !event ? [] : scan(scratch, event).runs;
    if (!pair && runs[0]?.[0]?.id !== id)
      return { ok: false, error: '組み方の提案を更新しました。対象を選び直してください。' };

    const ids = new Set(runs.flat().map(b => b.id));
    const convert = () => workspaceToProgram(scratch, javascriptGenerator as unknown as Blockly.CodeGenerator);
    const original = convert();
    const unrelated = (result: ReturnType<typeof convert>, skip: Set<string>) => {
      const byIndex = new Map(result.diagnostics.map(d => [d.index, d]));
      return result.errors.flatMap((message, index) => {
        const d = byIndex.get(index);
        return d && skip.has(d.blockId) && d.code === 'every-frame-only' ? [] :
          [JSON.stringify(d ? [d.code, d.blockId, message] : ['conversion', message])];
      });
    };
    const targetErrors = original.diagnostics.filter(d => ids.has(d.blockId) && d.code === 'every-frame-only');
    if (targetErrors.length !== ids.size) return { ok: false, error: '対象の配置を確認できませんでした。' };
    const remaining = unrelated(original, ids);
    const ignored = pair?.dest
      ? new Set(pair.source.getDescendants(false).map(block => block.id))
      : ids;
    const conflicts = new Set(motionConflicts(scratch, ignored).map(c => c.key));

    let guardId: string | undefined;
    if (pair) guardId = rewriteEvent(scratch, pair, mode, separateX);
    else for (const run of runs) rewrite(scratch, run, mode);
    const result = convert();
    const placeholder = pair && !pair.action && result.diagnostics.find(d => d.blockId === guardId && d.code === 'template-action');
    const newError = unrelated(result, new Set()).findIndex((key, index) => {
      if (placeholder && placeholder.index === index) return false;
      const i = remaining.indexOf(key);
      if (i < 0) return true;
      remaining.splice(i, 1);
      return false;
    });
    const targetError = result.diagnostics.find(d => ids.has(d.blockId));
    if (targetError || newError !== -1) {
      const index = targetError?.index ?? newError;
      return {
        ok: false,
        error: '組み替えると別の変換エラーが出ます。関連ブロックを確認してください。' + result.errors[index],
        blockId: result.diagnostics.find(d => d.index === index)?.blockId,
      };
    }

    const conflict = motionConflicts(scratch).find(c => !conflicts.has(c.key));
    if (conflict) return { ok: false, error: conflict.message + ' 関連ブロックを確認し、同じ位置や角度を毎フレーム決め直す処理を見直してください。', blockId: conflict.block.id };
    return { ok: true, before, after: Blockly.serialization.workspaces.save(scratch), guardId };
  } catch {
    return { ok: false, error: '組み替えを検証できませんでした。現在の構成を保持しました。' };
  } finally {
    try { scratch.dispose(); } finally { Blockly.Events.enable(); }
  }
}
