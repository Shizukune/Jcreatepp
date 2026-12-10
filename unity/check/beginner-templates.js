const fs = require('fs');
const path = require('path');
const vm = require('vm');
const ctx = vm.createContext({});
vm.runInContext(fs.readFileSync(path.join(__dirname, '../Jcreatepp/Editor/Core/jcreatepp-core.txt'), 'utf8'), ctx);
for (const kind of ['Interact', 'Toggle', 'Sequence', 'Conditional', 'Cooldown', 'Send', 'Receive']) {
  for (const mode of ['preview', 'insert']) {
    const text = fs.readFileSync(path.join(process.argv[2], `${kind}-${mode}.json`), 'utf8');
    const result = ctx.JcreateppCore.convert(text);
    if (!result.ok || result.errors.length || !result.code) throw new Error(`${kind}-${mode}: ${result.error} ${result.errors}`);
    if (kind === 'Send' && (!result.code.includes('$.onInteract') ||
        !result.code.includes('$.worldItemReference("receiver")') || !result.code.includes('.send("open"'))) {
      throw new Error(`Send-${mode}: expected click to send open`);
    }
    if (kind === 'Receive' && (!result.code.includes('$.onReceive') || !result.code.includes('msg === "open"'))) {
      throw new Error(`Receive-${mode}: expected a handler for open`);
    }
  }
}
console.log('beginner templates: all 14 C# workspaces convert in the shipped core');

const empty = fs.readFileSync(path.join(process.argv[2], 'Interact-empty.json'), 'utf8');
if (!ctx.JcreateppCore.convert(empty).errors.some(message => message.includes('ここに動作を置く'))) {
  throw new Error('empty Interact should ask for an action');
}

const ready = JSON.parse(fs.readFileSync(path.join(process.argv[2], 'Interact-insert.json'), 'utf8'));
const event = ready.blocks.blocks[0];
if (event.inputs.DO.block.type !== 'jcreatepp_add_position') throw new Error('expected the direct beginner movement');
event.inputs.DO.block = {
  id: 'intro-spin', type: 'jcreatepp_continuous_rotation', fields: { AXIS: 'Y' },
  inputs: { SPEED: { shadow: { type: 'math_number', fields: { NUM: 90 } } } },
};
const draft = JSON.stringify(ready);
const suggestion = ctx.JcreateppCore.convert(draft).motionSuggestions[0];
if (!suggestion || suggestion.id !== 'intro-spin' || suggestion.start) throw new Error('expected a prevalidated beginner suggestion');
const repaired = ctx.JcreateppCore.repairMotion(draft, suggestion.id, 'start');
const converted = ctx.JcreateppCore.convert(repaired.json);
if (!repaired.ok || converted.errors.length || !converted.code) throw new Error('beginner suggestion did not produce code');
vm.runInContext(fs.readFileSync(path.join(__dirname, '../Jcreatepp/Editor/Preview/Sim/jcreatepp-sim.txt'), 'utf8'), ctx);
const preview = ctx.JcreateppHost;
if (!preview.load(converted.code, 0, 0, 0, 0, 0, 0, 1).ok) throw new Error('preview could not load beginner repair');
preview.step(1 / 60);
if (preview.snapshot().euler[1] !== 0) throw new Error('beginner repair should wait for a click');
preview.fire('interact', '', '');
preview.step(1 / 60);
if (preview.snapshot().euler[1] < 1 || preview.snapshot().lastError) throw new Error('beginner preview did not rotate after click');
console.log('beginner motion: C# template, replacement, preflight, repair and preview checked');
