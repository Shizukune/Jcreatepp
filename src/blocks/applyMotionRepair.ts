import * as Blockly from 'blockly/core';

type State = ReturnType<typeof Blockly.serialization.workspaces.save>;

function loadWithoutEvents(state: State, ws: Blockly.Workspace): void {
  Blockly.Events.disable();
  try {
    Blockly.serialization.workspaces.load(state, ws);
  } finally {
    Blockly.Events.enable();
  }
}

export const MOTION_REPAIR_EVENT = 'jcreatepp_motion_repair';

class MotionRepairEvent extends Blockly.Events.Abstract {
  isBlank = false;
  type = MOTION_REPAIR_EVENT;

  constructor(ws: Blockly.Workspace, private before: State, private after: State) {
    super();
    this.workspaceId = ws.id;
    this.group = '';
    this.recordUndo = true;
  }

  run(forward: boolean): void {
    const ws = this.getEventWorkspace_();
    loadWithoutEvents(forward ? this.after : this.before, ws);
    const refresh = new MotionRepairEvent(ws, this.before, this.after);
    refresh.recordUndo = false;
    Blockly.Events.fire(refresh);
  }
}

/** Commit only after loading succeeds. No partial changes are published to Undo or listeners. */
export function applyMotionRepair(ws: Blockly.Workspace, before: State, after: State, adjustLayout?: () => void): void {
  if (JSON.stringify(Blockly.serialization.workspaces.save(ws)) !== JSON.stringify(before))
    throw new Error('対象が変更されました。');
  let applied = after;
  try {
    loadWithoutEvents(after, ws);
    if (adjustLayout) {
      Blockly.Events.disable();
      try {
        adjustLayout();
        applied = Blockly.serialization.workspaces.save(ws);
      } finally {
        Blockly.Events.enable();
      }
    }
  } catch (error) {
    loadWithoutEvents(before, ws);
    throw error;
  }
  Blockly.Events.fire(new MotionRepairEvent(ws, before, applied));
}
