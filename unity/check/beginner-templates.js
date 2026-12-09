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
