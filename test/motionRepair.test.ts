import { test } from 'node:test';
import * as assert from 'node:assert/strict';
import * as Blockly from 'blockly/core';
import * as fs from 'node:fs';
import * as path from 'node:path';
import * as vm from 'node:vm';
import { applyMotionRepair, MOTION_REPAIR_EVENT } from '../src/blocks/applyMotionRepair';
import { inspectMotion, prepareMotionRepair, type MotionMode } from '../src/blocks/motionRepair';
import { headerInMouth } from '../src/blocks/eventOverlap';
import { createRunner } from '../src/sim/runner';
import { b, bool, num, onEvent, workspace, xyz } from './build';
import { generateCode, loadWorkspace, saveWorkspace } from './harness';

const click = (body: ReturnType<typeof b>[]) => onEvent('jcreatepp_on_interact', body);
const frame = (body: ReturnType<typeof b>[]) => onEvent('jcreatepp_on_update', body);
const spin = () => b('jcreatepp_continuous_rotation', { fields: { AXIS: 'Y' }, inputs: { SPEED: num(90) } });
const sway = () => b('jcreatepp_oscillate', { fields: { AXIS: 'X' }, inputs: { SPEED: num(2), WIDTH: num(1) } });
const motionSuggestions = (ws: Blockly.Workspace) => inspectMotion(ws).suggestions;
const tick = () => new Promise(resolve => setTimeout(resolve, 20));

for (const type of ['jcreatepp_on_receive', 'jcreatepp_on_collide', 'jcreatepp_on_grab_start', 'jcreatepp_on_grab_end', 'jcreatepp_on_start']) {
  test(`motion assist supports ${type}`, () => {
    const action = spin();
    const event = onEvent(type, [action], type === 'jcreatepp_on_receive' ? { MESSAGE: 'open' } : undefined);
    const ws = loadWorkspace(workspace(event));
    const repair = prepareMotionRepair(ws, action.id, 'start');
    assert.ok(repair.ok, repair.ok ? undefined : repair.error);
    const result = loadWorkspace(repair.after);
    assert.equal(result.getBlockById(event.id)?.getInputTargetBlock('DO')?.type, 'jcreatepp_set_flag');
    assert.equal(result.getBlockById(action.id)?.getRootBlock().type, 'jcreatepp_on_update');
  });
  test(`event overlap supports ${type}`, () => {
    const event = onEvent(type, [], type === 'jcreatepp_on_receive' ? { MESSAGE: 'open' } : undefined);
    const update = frame([spin()]);
    const ws = loadWorkspace(workspace(event, update));
    const repair = prepareMotionRepair(ws, update.id, 'start', event.id);
    assert.ok(repair.ok, repair.ok ? undefined : repair.error);
    const result = loadWorkspace(repair.after);
    assert.equal(result.getBlockById(event.id)?.getInputTargetBlock('DO')?.type, 'jcreatepp_set_flag');
  });
}

test('receive motion preserves other message events and rejects event-only inputs', () => {
  const unsafe = b('jcreatepp_continuous_rotation', { fields: { AXIS: 'Y' }, inputs: { SPEED: b('jcreatepp_message_value_number') } });
  const event = onEvent('jcreatepp_on_receive', [unsafe], { MESSAGE: 'open' });
  const other = onEvent('jcreatepp_on_receive', [], { MESSAGE: 'close' });
  const ws = loadWorkspace(workspace(event, other));
  assert.equal(inspectMotion(ws).suggestions.length, 0);
  assert.ok(inspectMotion(ws).issues.some(issue => issue.id === unsafe.id));
  assert.equal(ws.getBlockById(other.id)?.getFieldValue('MESSAGE'), 'close');
});

test('receive suggestions identify each message and toggle only on the selected message', () => {
  const action = spin();
  const otherAction = sway();
  const event = onEvent('jcreatepp_on_receive', [action], { MESSAGE: 'open' });
  const other = onEvent('jcreatepp_on_receive', [otherAction], { MESSAGE: 'close' });
  const ws = loadWorkspace(workspace(event, other));
  assert.deepEqual(motionSuggestions(ws).map(s => s.label.split(' → ')[0]), [
    'メッセージ「open」を受信', 'メッセージ「close」を受信',
  ]);
  const repair = prepareMotionRepair(ws, action.id, 'toggle');
  assert.ok(repair.ok, repair.ok ? undefined : repair.error);
  const updated = loadWorkspace(repair.after);
  assert.equal(updated.getBlockById(otherAction.id)?.getRootBlock().id, other.id);
  const remaining = prepareMotionRepair(updated, otherAction.id, 'start');
  assert.ok(remaining.ok, remaining.ok ? undefined : remaining.error);
  const runner = createRunner(generateCode(remaining.after));
  const angle = () => runner.item.rotation.createEulerAngles().y;
  runner.start();
  runner.advance(0.2);
  assert.equal(angle(), 0);
  runner.receive('close');
  runner.advance(0.2);
  assert.equal(angle(), 0);
  runner.receive('open');
  runner.advance(0.2);
  const moving = angle();
  assert.notEqual(moving, 0);
  runner.receive('open');
  runner.advance(0.2);
  assert.equal(angle(), moving);
});

test('startup motion starts once and cannot offer start/stop', () => {
  const action = spin();
  const event = onEvent('jcreatepp_on_start', [action]);
  const update = frame([]);
  const ws = loadWorkspace(workspace(event, update));
  assert.equal(motionSuggestions(ws)[0].toggle, null);
  assert.equal(prepareMotionRepair(ws, action.id, 'toggle').ok, false);
  assert.equal(prepareMotionRepair(ws, update.id, 'toggle', event.id).ok, false);
  const { after } = plan(ws, 'start');
  const runner = createRunner(generateCode(after));
  runner.start();
  runner.advance(0.2);
  assert.notEqual(runner.item.rotation.createEulerAngles().y, 0);
});

function plan(ws: Blockly.Workspace, mode: MotionMode) {
  const candidate = motionSuggestions(ws)[0];
  assert.ok(candidate);
  const repair = prepareMotionRepair(ws, candidate.id, mode);
  assert.ok(repair.ok, repair.ok ? undefined : repair.error);
  return repair;
}

for (const [label, rotation, translation] of [
  ['rotation', true, false], ['oscillation', false, true], ['both', true, true],
] as const) {
  for (const mode of ['start', 'toggle'] as const) {
    test(`motion assist: ${label}, ${mode}`, () => {
      const actions = [...(rotation ? [spin()] : []), ...(translation ? [sway()] : [])];
      const ws = loadWorkspace(workspace(click(actions)));
      assert.equal(motionSuggestions(ws).length, 1);
      const { after } = plan(ws, mode);
      const reloaded = loadWorkspace(JSON.parse(JSON.stringify(after)));
      for (const action of actions) {
        const moved = reloaded.getBlockById(action.id)!;
        assert.equal(moved.getSurroundParent()?.type, 'jcreatepp_if');
        assert.equal(moved.getInputTargetBlock('SPEED')?.id, action.inputs?.SPEED.block.id);
      }
      const runner = createRunner(generateCode(saveWorkspace(reloaded)));
      const pose = () => [runner.item.position.x, runner.item.rotation.createEulerAngles().y];
      runner.start();
      runner.advance(0.3);
      assert.deepEqual(pose(), [0, 0]);
      runner.interact();
      runner.advance(0.3);
      const moving = pose();
      assert.equal(Math.abs(moving[0]) > 0.1, translation);
      assert.equal(Math.abs(moving[1]) > 1, rotation);
      runner.interact();
      runner.advance(0.3);
      if (mode === 'toggle') {
        assert.deepEqual(pose(), moving);
        runner.interact();
        runner.advance(0.3);
        assert.notDeepEqual(pose(), moving);
      } else assert.notDeepEqual(pose(), moving);
    });
  }
}

test('keeps one-shot order, reuses update, and avoids bool names', () => {
  const oneShot = b('jcreatepp_add_position', { inputs: xyz(0, 1, 0) });
  const existing = b('jcreatepp_set_bool_var', { fields: { VAR_NAME: '動作中' }, inputs: { VALUE: bool(true) } });
  const first = spin(), second = sway();
  const update = frame([existing]);
  const event = click([first, oneShot, second]);
  const ws = loadWorkspace(workspace(event, update));
  assert.equal(motionSuggestions(ws).length, 1);
  const { after } = plan(ws, 'start');
  const repaired = loadWorkspace(after);
  const setter = repaired.getBlockById(event.id)!.getInputTargetBlock('DO')!;
  assert.equal(setter.getFieldValue('FLAG_NAME'), '動作中2');
  assert.equal(setter.getNextBlock()?.id, oneShot.id);
  assert.equal(setter.getNextBlock()?.getNextBlock()?.type, 'jcreatepp_set_flag');
  const final = repaired;
  assert.equal(final.getTopBlocks(false).filter(b => b.type === 'jcreatepp_on_update').length, 1);
  assert.equal(final.getBlockById(update.id)!.getInputTargetBlock('DO')?.id, existing.id);
  const runner = createRunner(generateCode(after));
  runner.start();
  runner.interact();
  assert.equal(runner.item.position.y, 1, 'the one-shot action happens during the click');
  assert.equal(runner.item.position.x, 0, 'sway begins on update');
  runner.advance(0.3);
  assert.notEqual(runner.item.position.x, 0);
});

test('excludes nested, disabled and context-bound motion', () => {
  const nested = b('jcreatepp_if', { inputs: { CONDITION: bool(false) }, stmts: { DO: [spin()] } });
  const sequence = b('jcreatepp_sequence', { stmts: { DO: [sway()] } });
  const contextual = b('jcreatepp_oscillate', {
    inputs: { SPEED: b('jcreatepp_delta_time'), WIDTH: num(1) },
  });
  const target = spin();
  const update = frame([]);
  const event = click([nested, sequence, contextual, target]);
  const ws = loadWorkspace(workspace(event, update));
  assert.deepEqual(motionSuggestions(ws).map(c => c.id), [target.id]);
  for (const id of [update.id, event.id, target.id]) {
    const block = ws.getBlockById(id)!;
    block.setDisabledReason(true, 'test');
    assert.deepEqual(motionSuggestions(ws), []);
    block.setDisabledReason(false, 'test');
  }
});

test('reports conflicts independently of display warnings and leaves the input alone', () => {
  const target = spin();
  const ws = loadWorkspace(workspace(click([target]), frame([b('jcreatepp_set_rotation', { inputs: xyz(0, 1, 0) })])));
  const before = saveWorkspace(ws);
  const repaired = prepareMotionRepair(ws, target.id, 'start');
  assert.equal(repaired.ok, false);
  if (!repaired.ok) assert.match(repaired.error, /消えてしまいます/);
  assert.deepEqual(saveWorkspace(ws), before);
});

test('one undo/redo and failed apply preserves an existing undo and redo history', async () => {
  const target = spin();
  const ws = loadWorkspace(workspace(click([target])));
  await tick();
  ws.clearUndo();
  ws.getBlockById(target.id)!.setFieldValue('Z', 'AXIS');
  await tick();
  ws.getBlockById(target.id)!.setFieldValue('X', 'AXIS');
  await tick();
  ws.undo(false);
  await tick();
  const repair = plan(ws, 'toggle');
  const undo = [...ws.getUndoStack()];
  const redo = [...ws.getRedoStack()];

  const create = ws.newBlock.bind(ws);
  ws.newBlock = (type, id) => {
    if (type === 'jcreatepp_if') throw new Error('test failure after partial load');
    return create(type, id);
  };
  assert.throws(() => applyMotionRepair(ws, repair.before, repair.after), /partial load/);
  ws.newBlock = create;
  await tick();
  assert.deepEqual(saveWorkspace(ws), repair.before);
  assert.deepEqual(ws.getUndoStack(), undo);
  assert.deepEqual(ws.getRedoStack(), redo);

  const observed: boolean[] = [];
  ws.addChangeListener(event => { if (event.type === MOTION_REPAIR_EVENT) observed.push(event.recordUndo); });
  applyMotionRepair(ws, repair.before, repair.after);
  await tick();
  assert.equal(ws.getUndoStack().length, undo.length + 1);
  ws.undo(false);
  await tick();
  assert.deepEqual(saveWorkspace(ws), repair.before);
  ws.undo(true);
  await tick();
  assert.deepEqual(saveWorkspace(ws), repair.after);
  assert.deepEqual(observed, [true, false, false], 'save/preview listeners also run on undo and redo');
  assert.throws(() => applyMotionRepair(ws, repair.before, repair.after), /対象が変更/);
});

test('bundled Unity core generates the same code as the shared workspace repair', () => {
  const root = path.resolve(__dirname, '../..');
  const ctx = vm.createContext({});
  vm.runInContext(fs.readFileSync(path.join(root, 'unity/Jcreatepp/Editor/Core/jcreatepp-core.txt'), 'utf8'), ctx);
  const target = spin();
  const input = workspace(click([target, sway()]));
  const result = ctx.JcreateppCore.repairMotion(JSON.stringify(input), target.id, 'toggle');
  assert.ok(result.ok, result.error);
  const unity = ctx.JcreateppCore.convert(result.json);
  const web = generateCode(plan(loadWorkspace(input), 'toggle').after);
  assert.equal(unity.code, web);
  vm.runInContext(fs.readFileSync(path.join(root, 'unity/Jcreatepp/Editor/Preview/Sim/jcreatepp-sim.txt'), 'utf8'), ctx);
  const host = ctx.JcreateppHost;
  assert.ok(host.load(unity.code, 0, 0, 0, 0, 0, 0, 1).ok);
  const runner = createRunner(web);
  runner.start();
  for (let i = 0; i < 48; i++) {
    if ([8, 20, 32].includes(i)) {
      host.fire('interact', '', '');
      runner.interact();
    }
    host.step(1 / 60);
    runner.update(1 / 60);
    const snapshot = host.snapshot();
    assert.equal(snapshot.lastError, '');
    assert.ok(Math.abs(snapshot.position[0] - runner.item.position.x) < 1e-9);
    assert.ok(Math.abs(snapshot.euler[1] - runner.item.rotation.createEulerAngles().y) < 1e-9);
  }
});

test('when paused, a separate scripted transform is preserved on resuming', () => {
  const move = onEvent('jcreatepp_on_receive', [
    b('jcreatepp_set_position', { inputs: xyz(10, 2, 3) }),
    b('jcreatepp_set_rotation', { inputs: xyz(0, 120, 0) }),
  ], { MESSAGE: 'move' });
  const ws = loadWorkspace(workspace(click([spin(), sway()]), move));
  const runner = createRunner(generateCode(plan(ws, 'toggle').after));
  runner.start();
  runner.interact();
  runner.advance(0.3);
  runner.interact();
  runner.receive('move');
  runner.advance(0.3);
  assert.equal(runner.item.position.x, 10);
  assert.ok(Math.abs(runner.item.rotation.createEulerAngles().y - 120) < 0.01);
  runner.interact();
  runner.advance(1 / 60);
  assert.ok(Math.abs(runner.item.position.x - 10) < 0.05, 'oscillation resumes with a small offset from the new location');
  assert.ok(Math.abs(runner.item.rotation.createEulerAngles().y - 121.5) < 0.01);
});

test('rejects a new input error even while removing the placement error', () => {
  const broken = b('jcreatepp_continuous_rotation', {
    inputs: { SPEED: b('jcreatepp_number_var', { fields: { VAR_NAME: '' } }) },
  });
  const ws = loadWorkspace(workspace(click([broken])));
  const before = saveWorkspace(ws);
  assert.equal(motionSuggestions(ws)[0]?.id, broken.id);
  const repair = prepareMotionRepair(ws, broken.id, 'start');
  assert.equal(repair.ok, false);
  if (!repair.ok) assert.match(repair.error, /別の変換エラー/);
  assert.deepEqual(saveWorkspace(ws), before);
});

test('external transform changes keep rotation relative but an isolated oscillation retains its center', () => {
  const ws = loadWorkspace(workspace(click([spin(), sway()])));
  const runner = createRunner(generateCode(plan(ws, 'toggle').after));
  runner.start();
  runner.interact();
  runner.advance(0.3);
  runner.interact();
  runner.item.position.x = 10;
  runner.item.rotation.setFromEulerAngles(0, 120, 0);
  runner.advance(0.3);
  assert.equal(runner.item.position.x, 10);
  runner.interact();
  runner.advance(1 / 60);
  assert.ok(Math.abs(runner.item.position.x) <= 1, 'the non-composed oscillation uses its original center');
  assert.ok(Math.abs(runner.item.rotation.createEulerAngles().y - 121.5) < 0.01);
});

for (const fromTemplate of [false, true]) {
  for (const mode of ['start', 'toggle'] as const) {
    test(`direct true condition: ${fromTemplate ? 'template' : 'manual'}, ${mode}`, () => {
      const condition = bool(true);
      const action = spin();
      const oneShot = b('jcreatepp_add_position', { inputs: xyz(0, 1, 0) });
      const guard = b('jcreatepp_if', { inputs: { CONDITION: condition }, stmts: { DO: [action, oneShot] } });
      if (fromTemplate) Object.assign(guard, { data: 'jcreatepp.template.action' });
      const ws = loadWorkspace(workspace(click([guard])));
      const assessment = inspectMotion(ws);
      assert.equal(assessment.suggestions[0]?.id, action.id);
      assert.equal(assessment.suggestions[0]?.[mode], null);
      const { after } = plan(ws, mode);
      const repaired = loadWorkspace(after);
      const sameGuard = repaired.getBlockById(guard.id)!;
      assert.equal(sameGuard.getInputTargetBlock('CONDITION')?.id, condition.id);
      assert.equal(sameGuard.getInputTargetBlock('DO')?.getNextBlock()?.id, oneShot.id);
      assert.equal(sameGuard.data, fromTemplate ? 'jcreatepp.template.action' : null);
      const runner = createRunner(generateCode(after));
      runner.start();
      runner.interact();
      runner.advance(0.3);
      const angle = runner.item.rotation.createEulerAngles().y;
      runner.interact();
      runner.advance(0.3);
      assert.equal(runner.item.position.y, 2, 'one-shot runs on either click regardless of motion mode');
      assert.equal(runner.item.rotation.createEulerAngles().y === angle, mode === 'toggle');
    });
  }
}

test('mixed placement leaves the unsupported block connected and explains that manual work remains', () => {
  const supported = spin();
  const unsupported = b('jcreatepp_timed_random_warp');
  const ws = loadWorkspace(workspace(click([supported, unsupported])));
  const assessment = inspectMotion(ws);
  assert.equal(assessment.suggestions[0]?.start, null);
  assert.equal(assessment.issues[0]?.id, unsupported.id);
  const result = loadWorkspace(plan(ws, 'start').after);
  assert.equal(result.getBlockById(unsupported.id)?.getSurroundParent()?.type, 'jcreatepp_on_interact');
  assert.equal(result.getBlockById(supported.id)?.getSurroundParent()?.type, 'jcreatepp_if');
  assert.equal(inspectMotion(result).suggestions.length, 0);
  assert.equal(inspectMotion(result).issues[0]?.id, unsupported.id);
});

test('a second repair appends after user edits to the existing update chain', () => {
  const first = spin();
  const event = click([first]);
  const initial = loadWorkspace(workspace(event));
  const next = loadWorkspace(plan(initial, 'start').after);
  const update = next.getTopBlocks(false).find(b => b.type === 'jcreatepp_on_update')!;
  const guard = update.getInputTargetBlock('DO')!;
  next.getBlockById(first.id)!.setFieldValue('Z', 'AXIS');
  const custom = Blockly.serialization.blocks.append(
    b('jcreatepp_add_position', { inputs: xyz(0, 0.1, 0) }), next, { recordUndo: false });
  guard.nextConnection!.connect(custom.previousConnection!);
  const second = Blockly.serialization.blocks.append(sway(), next, { recordUndo: false });
  next.getBlockById(event.id)!.getInputTargetBlock('DO')!.nextConnection!.connect(second.previousConnection!);

  const result = loadWorkspace(plan(next, 'toggle').after);
  const sameGuard = result.getBlockById(update.id)!.getInputTargetBlock('DO')!;
  assert.equal(sameGuard.id, guard.id);
  assert.equal(result.getBlockById(first.id)!.getFieldValue('AXIS'), 'Z');
  assert.equal(sameGuard.getNextBlock()?.id, custom.id);
  assert.equal(sameGuard.getNextBlock()?.getNextBlock()?.getInputTargetBlock('DO')?.id, second.id);
});

test('preflight disables both actions and identifies the related block on conflict', () => {
  const fixed = b('jcreatepp_set_rotation', { inputs: xyz(0, 1, 0) });
  const ws = loadWorkspace(workspace(click([spin()]), frame([fixed])));
  const { suggestions } = inspectMotion(ws);
  assert.equal(suggestions[0]?.start?.id, fixed.id);
  assert.equal(suggestions[0]?.toggle?.id, fixed.id);
});

test('drop geometry needs the leading header inside the statement mouth', () => {
  const mouth = { left: 20, top: 35, right: 100, bottom: 57 };
  const header = { left: 23, top: 29, right: 140, bottom: 63 };
  assert.equal(headerInMouth(header, mouth), true, 'a large body does not have to fit');
  assert.equal(headerInMouth({ ...header, top: 1, bottom: 35 }, mouth), false, 'owner header');
  assert.equal(headerInMouth({ ...header, top: 13, bottom: 43 }, mouth), true, 'offset toward the owner header');
  assert.equal(headerInMouth({ ...header, left: -2, right: 21 }, mouth), false, 'grazing the outer edge');
  assert.equal(headerInMouth({ ...header, left: -400, right: 30 }, mouth), false, 'far edge of a wide header');
  assert.equal(headerInMouth({ ...header, left: 104, right: 210 }, mouth), false, 'independent placement');
});

for (const mode of ['start', 'toggle'] as const) {
  test(`empty overlapped event permits filling the validated gate later (${mode})`, () => {
    const clickEvent = click([]);
    const frameEvent = frame([]);
    const input = loadWorkspace(workspace(clickEvent, frameEvent));
    const plan = prepareMotionRepair(input, frameEvent.id, mode, clickEvent.id);
    assert.ok(plan.ok, plan.ok ? undefined : plan.error);
    assert.throws(() => generateCode(plan.after), /ここに続けたい動作を置く/);
    const restored = loadWorkspace(JSON.parse(JSON.stringify(plan.after)));
    const guard = restored.getBlockById(plan.guardId!)!;
    assert.equal(guard.getSurroundParent()?.id, frameEvent.id, 'keeps the independent update event ID');
    const action = Blockly.serialization.blocks.append(spin(), restored, { recordUndo: false });
    guard.getInput('DO')!.connection!.connect(action.previousConnection!);
    const runner = createRunner(generateCode(saveWorkspace(restored)));
    runner.start();
    runner.advance(0.3);
    assert.equal(runner.item.rotation.createEulerAngles().y, 0);
    runner.interact();
    runner.advance(0.3);
    const angle = runner.item.rotation.createEulerAngles().y;
    assert.ok(angle > 1);
    runner.interact();
    runner.advance(0.3);
    assert.equal(runner.item.rotation.createEulerAngles().y === angle, mode === 'toggle');
  });
}

test('overlap merger gates only the dropped event and keeps the independent body first', () => {
  const clickEvent = click([b('jcreatepp_add_position', { inputs: xyz(0, 1, 0) })]);
  const originalMove = b('jcreatepp_add_position', { inputs: xyz(0, 0, 0.01) });
  const existing = frame([originalMove]);
  const motion = spin();
  const dropped = frame([motion, sway()]);
  const ws = loadWorkspace(workspace(clickEvent, existing, dropped));
  const plan = prepareMotionRepair(ws, dropped.id, 'start', clickEvent.id);
  assert.ok(plan.ok, plan.ok ? undefined : plan.error);
  const repaired = loadWorkspace(plan.after);
  assert.equal(repaired.getBlockById(dropped.id), null);
  assert.equal(repaired.getBlockById(existing.id)!.getInputTargetBlock('DO')?.id, originalMove.id);
  assert.equal(repaired.getBlockById(plan.guardId!)?.getInputTargetBlock('DO')?.id, motion.id);
  const runner = createRunner(generateCode(plan.after));
  runner.start();
  runner.advance(0.1);
  assert.ok(runner.item.position.z > 0);
  assert.equal(runner.item.position.x, 0);
  runner.interact();
  runner.advance(0.3);
  assert.equal(runner.item.position.y, 1);
  assert.ok(runner.item.rotation.createEulerAngles().y > 1);
  assert.notEqual(runner.item.position.x, 0);
});

test('overlap repair rejects stale IDs and new frame conflicts without editing', () => {
  const clickEvent = click([]);
  const dropped = frame([spin()]);
  const existing = frame([b('jcreatepp_set_rotation', { inputs: xyz(0, 1, 0) })]);
  const ws = loadWorkspace(workspace(clickEvent, existing, dropped));
  const before = saveWorkspace(ws);
  assert.equal(prepareMotionRepair(ws, dropped.id, 'start', 'stale').ok, false);
  const plan = prepareMotionRepair(ws, dropped.id, 'start', clickEvent.id);
  // A conflict can already be present because the two independent frame events both write
  // rotation. Merging them must not make that ambiguous setup runnable.
  assert.equal(plan.ok, false);
  if (!plan.ok) assert.equal(plan.blockId, existing.inputs?.DO.block.id);
  assert.deepEqual(saveWorkspace(ws), before);

  const annotated = loadWorkspace(workspace(clickEvent, existing, { ...dropped, data: 'draft note' } as typeof dropped));
  const blocked = prepareMotionRepair(annotated, dropped.id, 'start', clickEvent.id);
  assert.equal(blocked.ok, false);
  if (!blocked.ok) {
    assert.equal(blocked.blockId, dropped.id);
    assert.match(blocked.error, /メモ/);
  }
});

test('overlap repair ignores rotation inside a disabled condition', () => {
  const fixed = b('jcreatepp_set_rotation', { inputs: xyz(0, 1, 0) });
  const condition = b('jcreatepp_if', { inputs: { CONDITION: bool(true) }, stmts: { DO: [fixed] } });
  const clickEvent = click([]);
  const dropped = frame([spin()]);
  const ws = loadWorkspace(workspace(clickEvent, frame([condition]), dropped));
  const parent = ws.getBlockById(condition.id)!;
  parent.setDisabledReason(true, 'test');
  assert.equal(prepareMotionRepair(ws, dropped.id, 'start', clickEvent.id).ok, true);

  parent.setDisabledReason(false, 'test');
  const blocked = prepareMotionRepair(ws, dropped.id, 'start', clickEvent.id);
  assert.equal(blocked.ok, false);
  if (!blocked.ok) assert.equal(blocked.blockId, fixed.id);
});
