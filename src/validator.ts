/**
 * Realtime validation for the Blockly workspace.
 */

import * as Blockly from 'blockly/core';
import {
  UNIQUE_EVENT_BLOCK_TYPES,
  BLOCK_CONTEXT_RULES,
  isEventBlock,
  isContextAllowed,
  eventLabel,
  valueBlockLabel,
  type EventContext,
} from './blocks/context';
import { blockLabel, placementError, valueInSequenceError } from './blocks/placement';
import { CHANNEL_LABEL, channelsWrittenBy, uncombinable, type Channel } from './blocks/motion';
import { blockVariableAccess, neverSetMessage } from './blocks/variableBlocks';
import { variableStateKey } from './variables';
import { utf8ByteLength } from './utf8';

const MESSAGE_TYPE_MAX_BYTES = 100;

function validateMessageType(message: string, label: string = 'メッセージ名'): string | null {
  if (!message.trim()) {
    return `${label}を入力してください。`;
  }
  if (utf8ByteLength(message) > MESSAGE_TYPE_MAX_BYTES) {
    return `${label}はUTF-8で${MESSAGE_TYPE_MAX_BYTES}byte以内にしてください。`;
  }
  return null;
}

export function validateWorkspace(workspace: Blockly.Workspace): void {
  for (const [block, message] of collectWarnings(workspace)) {
    block.setWarningText(message);
  }
}

/** Warning text per block (null = no warning). Does not touch the UI. */
export function collectWarnings(workspace: Blockly.Workspace): Map<Blockly.Block, string | null> {
  const allBlocks = workspace.getAllBlocks(false);
  const warnings = new Map<Blockly.Block, string | null>();

  const warn = (block: Blockly.Block, message: string | null) => {
    if (!warnings.has(block) || warnings.get(block) === null) {
      warnings.set(block, message);
    }
  };

  const eventBlocksByType: Record<string, Blockly.Block[]> = {};
  for (const block of allBlocks) {
    warnings.set(block, null);
    if (isEventBlock(block.type)) {
      eventBlocksByType[block.type] ??= [];
      eventBlocksByType[block.type].push(block);
    }
  }

  for (const type of UNIQUE_EVENT_BLOCK_TYPES) {
    const blocks = eventBlocksByType[type] || [];
    if (blocks.length > 1) {
      for (const block of blocks) {
        warn(block, `${eventLabel(type)}が${blocks.length}個あります。同じ種類のイベントは1つまでにしてください。`);
      }
    }
  }

  const rideTemplates = allBlocks.filter((b) => b.type === 'jcreatepp_ride_template');
  for (const block of rideTemplates) {
    if (rideTemplates.length > 1) {
      warn(block, '乗り物ギミックはワークスペースに1つだけ置けます。');
    } else if (findEventContext(block)) {
      warn(block, '乗り物ギミックはイベントの中に入れず、単独で配置してください。');
    }
  }

  const chaseTemplates = allBlocks.filter((b) => b.type === 'jcreatepp_chase_template');
  for (const block of chaseTemplates) {
    if (chaseTemplates.length > 1) {
      warn(block, '追いかけるギミックはワークスペースに1つだけ置けます。');
    } else if (findEventContext(block)) {
      warn(block, '追いかけるギミックはイベントの中に入れず、単独で配置してください。');
    }
  }

  for (const block of allBlocks) {
    const ctx = findEventContext(block);

    if (isStatementBlock(block) && !ctx) {
      warn(block, 'このブロックはイベントブロックの中に配置してください。');
    }

    const rules = BLOCK_CONTEXT_RULES[block.type];
    if (rules !== undefined && rules.length > 0) {
      if (!ctx) {
        warn(block, `${valueBlockLabel(block.type)}はイベントブロックの中でのみ使えます。`);
      } else if (!isContextAllowed(block.type, ctx)) {
        const allowedNames = rules.map((r) => eventLabel(r)).join(' / ');
        warn(block, `${valueBlockLabel(block.type)}は${allowedNames}の中でのみ使えます。`);
      }
    }

    const valueError = valueInSequenceError(block.type, isInsideSequence(block));
    if (valueError) {
      warn(block, valueError);
    }

    // Statement placement (shared with conversion errors: src/blocks/placement.ts)
    if (ctx && isStatementBlock(block)) {
      const placement = placementError(block.type, {
        event: ctx,
        inSequence: isInsideSequence(block),
        inIf: isInsideIfWithinCurrentSequence(block),
        inRunFor: isInsideRunForSeconds(block),
      });
      if (placement) {
        warn(block, placement);
      }
    }

    validateNames(block, warn);
    validateMessageBlock(block, warn);
  }

  // Variables that are read but never set anywhere (only blocks inside events run).
  const setVariables = new Set<string>();
  for (const block of allBlocks) {
    const access = blockVariableAccess(block.type, (field) => block.getFieldValue(field));
    if (access?.write && findEventContext(block)) {
      setVariables.add(variableStateKey(access.kind, access.name));
    }
  }
  for (const block of allBlocks) {
    const access = blockVariableAccess(block.type, (field) => block.getFieldValue(field));
    if (!access?.read || !findEventContext(block)) continue;
    const name = access.name;
    // Empty names are reported by validateNames; flags named true / false are literals.
    if (!name.trim() || (block.type === 'jcreatepp_flag' && (name.trim() === 'true' || name.trim() === 'false'))) continue;
    if (!setVariables.has(variableStateKey(access.kind, name))) {
      warn(block, neverSetMessage(access.kind, name));
    }
  }

  for (const conflict of motionConflicts(workspace)) {
    const prior = warnings.get(conflict.block);
    warnings.set(conflict.block, prior ? prior + '\n' + conflict.message : conflict.message);
  }

  return warnings;
}

/** Whether the block runs: inside an event, or a gimmick placed on its own (not a loose block). */
export function blockRuns(block: Blockly.Block): boolean {
  return !!findEventContext(block) || block.type === 'jcreatepp_ride_template' || block.type === 'jcreatepp_chase_template';
}

/**
 * Moves that cannot be added up. Blocks that move the same thing (position / rotation) are normally
 * combined by the generated code (src/codegen/pose.ts); these are the exceptions, where the result
 * would be one block's move only.
 */
export function motionConflicts(workspace: Blockly.Workspace, ignored = new Set<string>()) {
  const allBlocks = workspace.getAllBlocks(false).filter(
    b => b.isEnabled() && !b.getInheritedDisabled() && !ignored.has(b.id),
  );
  const conflicts: { block: Blockly.Block; key: string; message: string }[] = [];
  for (const channel of ['position', 'rotation'] as Channel[]) {
    const writers = allBlocks.filter((b) => blockRuns(b) && channelsWrittenBy(b.type).includes(channel));
    if (writers.length < 2) continue;
    const others = (self: Blockly.Block) => {
      const labels = [...new Set(writers.filter((b) => b !== self).map((b) => blockLabel(b.type)))];
      return labels.map((l) => `「${l}」`).join('');
    };
    const what = CHANNEL_LABEL[channel];
    for (const block of writers) {
      const kind = uncombinable(block.type, channel, findEventContext(block));
      const warn = (message: string) => conflicts.push({ block, message,
        key: JSON.stringify([kind, channel, block.id, writers.filter(b => b !== block).map(b => b.id).sort()]),
      });
      switch (kind) {
        case 'physics':
          warn(`「${blockLabel(block.type)}」は物理でアイテムを動かすので、ほかに${what}を動かすブロック（${others(block)}）と動きを足し合わせられません。`);
          break;
        case 'chase':
          warn(`追いかけるギミックは毎フレーム向きを決め直すので、ほかに${what}を変えるブロック（${others(block)}）の回転は消えてしまいます。`);
          break;
        case 'set':
          warn(`「${blockLabel(block.type)}」を「毎フレーム」の中で使うと毎フレーム${what}が決め直されるので、ほかに${what}を動かすブロック（${others(block)}）の動きは消えてしまいます。`);
          break;
      }
    }
  }
  return conflicts;
}

function validateNames(block: Blockly.Block, warn: (block: Blockly.Block, message: string | null) => void): void {
  if (block.type === 'jcreatepp_flag' || block.type === 'jcreatepp_set_flag') {
    const name = block.getFieldValue('FLAG_NAME') || '';
    if (!name.trim()) {
      warn(block, 'フラグ名を入力してください。');
    } else if (name.trim() === 'true' || name.trim() === 'false') {
      warn(block, 'true / false は条件そのものです。フラグ名には使わず、真偽値の true / false ブロックを使ってください。');
    } else if (name.startsWith('__jpp_') || name.startsWith('jpp.')) {
      warn(block, 'jpp. / __jpp_ から始まる名前はシステム用のため使用できません。');
    }
  }

  if (
    block.type === 'jcreatepp_number_var' ||
    block.type === 'jcreatepp_set_number_var' ||
    block.type === 'jcreatepp_change_number_var' ||
    block.type === 'jcreatepp_string_var' ||
    block.type === 'jcreatepp_set_string_var' ||
    block.type === 'jcreatepp_bool_var' ||
    block.type === 'jcreatepp_set_bool_var'
  ) {
    const name = block.getFieldValue('VAR_NAME') || '';
    if (!name.trim()) {
      warn(block, '変数名を入力してください。');
    } else if (name.startsWith('__jpp_') || name.startsWith('jpp.')) {
      warn(block, 'jpp. / __jpp_ から始まる名前はシステム用のため使用できません。');
    }
  }

  if (
    block.type === 'jcreatepp_cooldown_active' ||
    block.type === 'jcreatepp_cooldown_remaining' ||
    block.type === 'jcreatepp_start_cooldown'
  ) {
    const name = block.getFieldValue('COOLDOWN_NAME') || '';
    if (!name.trim()) {
      warn(block, 'クールダウン名を入力してください。');
    } else if (name.startsWith('__jpp_') || name.startsWith('jpp.')) {
      warn(block, 'jpp. / __jpp_ から始まる名前はシステム用のため使用できません。');
    }
  }

  if (block.type === 'jcreatepp_play_audio') {
    const audioId = block.getFieldValue('AUDIO_ID') || '';
    if (!audioId.trim()) {
      warn(block, '音のIDを入力してください。');
    }
  }

  if (block.type === 'jcreatepp_set_subnode_text' || block.type === 'jcreatepp_set_component_enabled') {
    const subNodeName = block.getFieldValue('SUBNODE_NAME') || '';
    if (!subNodeName.trim()) {
      warn(block, 'サブノード名を入力してください。');
    }
  }
}

function validateMessageBlock(
  block: Blockly.Block,
  warn: (block: Blockly.Block, message: string | null) => void,
): void {
  const sendMessageTypes = new Set([
    'jcreatepp_on_receive',
    'jcreatepp_send_message',
    'jcreatepp_send_message_value',
    'jcreatepp_send_message_to_item',
    'jcreatepp_send_message_value_to_item',
    'jcreatepp_reply_message',
    'jcreatepp_reply_message_value',
    'jcreatepp_send_message_to_collision',
    'jcreatepp_send_message_value_to_collision',
    'jcreatepp_send_message_once',
    'jcreatepp_send_message_value_once',
    'jcreatepp_send_message_to_item_once',
    'jcreatepp_send_message_value_to_item_once',
    'jcreatepp_reply_message_once',
    'jcreatepp_reply_message_value_once',
    'jcreatepp_send_message_to_collision_once',
    'jcreatepp_send_message_value_to_collision_once',
  ]);

  if (!sendMessageTypes.has(block.type)) {
    return;
  }

  const message = block.getFieldValue('MESSAGE') || '';
  const label = block.type === 'jcreatepp_on_receive'
    ? 'メッセージ名'
    : block.type.startsWith('jcreatepp_reply')
      ? '返信するメッセージ名'
      : '送信するメッセージ名';
  const warning = validateMessageType(message, label);
  if (warning) {
    warn(block, warning);
  }

  if (block.type !== 'jcreatepp_on_receive' && !block.type.endsWith('_once') &&
      (block.getFieldValue('ITEM_NAME') == null || String(block.getFieldValue('ITEM_NAME')).trim() !== '')) {
    let parent = block.getSurroundParent();
    while (parent) {
      // An edge guard around the action limits execution. A loop inside that guard still repeats.
      if (parent.type === 'jcreatepp_if_edge' || parent.type === 'jcreatepp_sequence') break;
      if (parent.type === 'jcreatepp_on_update' || parent.type === 'jcreatepp_run_for_seconds') {
        warn(block, 'この送信は毎フレーム実行されます。条件が成立している間も繰り返し送り、送信制限や受信側の連続動作につながります。成立時だけ送る場合は「もし〜になった瞬間だけ実行」、間隔を空ける場合はクールダウンを使ってください。');
        break;
      }
      parent = parent.getSurroundParent();
    }
  }

  if (
    block.type === 'jcreatepp_send_message_to_item' ||
    block.type === 'jcreatepp_send_message_value_to_item' ||
    block.type === 'jcreatepp_send_message_to_item_once' ||
    block.type === 'jcreatepp_send_message_value_to_item_once'
  ) {
    const itemName = block.getFieldValue('ITEM_NAME') || '';
    if (!itemName.trim()) {
      warn(block, '送信先アイテムの参照名を入力してください。');
    }
  }


}

export function findEventContext(block: Blockly.Block): EventContext | null {
  let current: Blockly.Block | null = block.getSurroundParent();
  while (current) {
    if (isEventBlock(current.type)) {
      return current.type;
    }
    current = current.getSurroundParent();
  }

  let parent: Blockly.Block | null = block.getParent();
  while (parent) {
    if (isEventBlock(parent.type)) {
      return parent.type;
    }
    parent = parent.getParent();
  }

  return null;
}

export function isInsideSequence(block: Blockly.Block): boolean {
  let current: Blockly.Block | null = block.getSurroundParent();
  while (current) {
    if (current.type === 'jcreatepp_sequence') {
      return true;
    }
    current = current.getSurroundParent();
  }
  return false;
}

export function isInsideIfWithinCurrentSequence(block: Blockly.Block): boolean {
  let current: Blockly.Block | null = block.getSurroundParent();
  while (current) {
    if (current.type === 'jcreatepp_sequence') {
      return false;
    }
    if (current.type === 'jcreatepp_if' || current.type === 'jcreatepp_if_else' || current.type === 'jcreatepp_if_edge') {
      return true;
    }
    current = current.getSurroundParent();
  }
  return false;
}

export function isInsideRunForSeconds(block: Blockly.Block): boolean {
  let current: Blockly.Block | null = block.getSurroundParent();
  while (current) {
    if (current.type === 'jcreatepp_sequence') {
      return false;
    }
    if (current.type === 'jcreatepp_run_for_seconds') {
      return true;
    }
    current = current.getSurroundParent();
  }
  return false;
}

function isStatementBlock(block: Blockly.Block): boolean {
  return !!(block.previousConnection || block.nextConnection);
}
