/* Run after npm run build. CHROME_PATH can select a local Chrome/Chromium binary. */
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { pathToFileURL } = require('node:url');

const root = path.resolve(__dirname, '..');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));

async function until(read, label, attempts = 100) {
  for (let attempt = 0; attempt < attempts; attempt++) {
    const value = await read();
    if (value) return value;
    await delay(50);
  }
  throw new Error('Timed out waiting for ' + label);
}

async function run() {
  const temp = await fs.realpath(os.tmpdir());
  const profile = await fs.mkdtemp(path.join(temp, 'jcreatepp-browser-'));
  const chromePath = process.env.CHROME_PATH || (process.platform === 'win32'
    ? path.join(process.env.ProgramFiles || 'C:/Program Files', 'Google/Chrome/Application/chrome.exe')
    : 'chromium');
  const page = pathToFileURL(path.join(root, 'dist/index.html')).href;
  const chrome = spawn(chromePath, [
    '--headless', '--disable-gpu', '--disable-background-networking', '--no-first-run',
    '--window-size=1500,950', '--remote-debugging-port=0', '--user-data-dir=' + profile, page,
  ], { windowsHide: true, stdio: ['ignore', 'ignore', 'pipe'] });
  let chromeErrors = '';
  chrome.stderr.setEncoding('utf8');
  chrome.stderr.on('data', chunk => { chromeErrors = (chromeErrors + chunk).slice(-6000); });
  const exited = new Promise(resolve => chrome.once('exit', resolve));
  let launchError;
  chrome.on('error', error => { launchError = error; });
  let socket;
  let send;
  try {
    const port = await until(async () => {
      if (launchError) throw launchError;
      if (chrome.exitCode !== null || chrome.signalCode !== null)
        throw new Error('Chrome exited during startup (' + (chrome.exitCode ?? chrome.signalCode) + ').');
      const info = await fs.readFile(path.join(profile, 'DevToolsActivePort'), 'utf8').catch(() => '');
      return info.split(/\r?\n/)[0];
    }, 'Chrome', 400);
    const targets = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json();
    socket = new WebSocket(targets.find(target => target.type === 'page').webSocketDebuggerUrl);
    await new Promise((resolve, reject) => {
      socket.onopen = resolve;
      socket.onerror = reject;
    });
    let requestId = 0;
    const pending = new Map();
    socket.onmessage = ({ data }) => {
      const message = JSON.parse(data);
      const response = pending.get(message.id);
      if (!response) return;
      pending.delete(message.id);
      if (message.error) response.reject(new Error(message.error.message));
      else response.resolve(message.result);
    };
    send = (method, params) => new Promise((resolve, reject) => {
      const id = ++requestId;
      pending.set(id, { resolve, reject });
      socket.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async expression => {
      const response = await send('Runtime.evaluate', { expression, returnByValue: true });
      if (response.exceptionDetails) throw new Error(response.exceptionDetails.exception.description);
      return response.result.value;
    };
    const mouse = (type, point, pressed = false) => send('Input.dispatchMouseEvent', {
      type, ...point, button: type === 'mouseMoved' ? 'none' : 'left',
      buttons: pressed ? 1 : 0, clickCount: type === 'mouseMoved' ? 0 : 1,
    });
    const drag = async ({ from, to }) => {
      await mouse('mouseMoved', from);
      await mouse('mousePressed', from, true);
      await mouse('mouseMoved', { x: from.x - 25, y: from.y }, true);
      await mouse('mouseMoved', to, true);
      await mouse('mouseReleased', to);
    };

    await until(() => evaluate('!!window.workspace'), 'the block editor');
    await evaluate(`(() => {
      const ws = window.workspace;
      const blockly = window.Blockly;
      window.overlapTest = {
        reset() {
          blockly.Events.disable();
          try { ws.clear(); } finally { blockly.Events.enable(); }
          this.click = blockly.serialization.blocks.append({type:'jcreatepp_on_interact',x:80,y:80}, ws);
          this.unrelated = blockly.serialization.blocks.append({id:'unrelated-motion-test',type:'math_number',x:700,y:400}, ws);
        },
        get frame() { return ws.getTopBlocks(false).find(block => block.type === 'jcreatepp_on_update'); },
        point(block, x, y) {
          const p = new DOMPoint(x,y).matrixTransform(block.getSvgRoot().getScreenCTM());
          return { x:p.x, y:p.y };
        },
        points(block, offset = 0, grabX = 15) {
          const mouth = this.click.getInput('DO').connection.getOffsetInBlock();
          const header = block.getInput('DO').connection.getOffsetInBlock().y;
          return {
            from:this.point(block,grabX,17),
            to:this.point(this.click,mouth.x+3+grabX,mouth.y+27-header/2+offset),
          };
        },
        button(text) {
          return [...document.querySelectorAll('#motionAssist button')].find(button => button.textContent === text);
        }
      };
      overlapTest.reset();
      const events = ws.getToolbox().getToolboxItems().find(item => item.getName().includes('イベント'));
      ws.getToolbox().setSelectedItem(events);
    })()`);
    await until(() => evaluate("workspace.getFlyout().getWorkspace().getTopBlocks(false).some(b => b.type === 'jcreatepp_on_update')"), 'the event palette');
    const proposal = "!!overlapTest.button('クリックで開始（おすすめ）')";
    await drag(await evaluate(`overlapTest.points(workspace.getFlyout().getWorkspace().getTopBlocks(false)
      .find(block => block.type === 'jcreatepp_on_update'), -8)`));
    await until(() => evaluate(proposal), 'a proposal from an offset palette drop');

    await evaluate("overlapTest.button('別々のイベントとして使う').click()");
    assert.equal(await evaluate(proposal), false);
    assert.equal(await evaluate("!!overlapTest.frame && !overlapTest.click.getInputTargetBlock('DO')"), true);
    const samePosition = await evaluate('overlapTest.points(overlapTest.frame).from');
    await drag({ from: samePosition, to: samePosition });
    await until(() => evaluate(proposal), 'a proposal after returning to the same location');

    await drag(await evaluate(`({
      from:overlapTest.points(overlapTest.frame).from,
      to:overlapTest.point(overlapTest.click,250,160)
    })`));
    await until(async () => !(await evaluate(proposal)), 'dismissal after a separate drop');

    await evaluate('workspace.setScale(0.5)');
    await delay(100);
    await drag({ from: { x: 650, y: 370 }, to: { x: 735, y: 410 } });
    assert.equal(await evaluate(proposal), false, 'panning cannot create a proposal');
    await drag(await evaluate('overlapTest.points(overlapTest.frame)'));
    await until(() => evaluate(proposal), 'a proposal at 50% zoom');
    const beforeRepair = await evaluate('JSON.stringify(Blockly.serialization.workspaces.save(workspace))');
    await evaluate("overlapTest.button('クリックで開始（おすすめ）').click()");
    const afterRepair = await evaluate(`(() => {
      const click = workspace.getBlockById(overlapTest.click.id);
      const flag = click.getInputTargetBlock('DO');
      const frame = overlapTest.frame;
      if (flag.getBoundingRectangle().right >= frame.getBoundingRectangle().left) throw Error('repaired events overlap');
      const other = workspace.getBlockById('unrelated-motion-test').getRelativeToSurfaceXY();
      if (other.x !== 700 || other.y !== 400) throw Error('repair moved an unrelated block');
      return JSON.stringify(Blockly.serialization.workspaces.save(workspace));
    })()`);
    await until(() => evaluate("workspace.getUndoStack().at(-1)?.type === 'jcreatepp_motion_repair'"), 'the repair in Undo history');
    await evaluate('workspace.undo(false)');
    assert.equal(await evaluate('JSON.stringify(Blockly.serialization.workspaces.save(workspace))'), beforeRepair);
    await evaluate('workspace.undo(true)');
    assert.equal(await evaluate('JSON.stringify(Blockly.serialization.workspaces.save(workspace))'), afterRepair);
    await until(() => evaluate("document.querySelector('#motionAssist').textContent.includes('続けたい動作')"),
      'continuation placeholder guidance after Redo');
    await evaluate(`(() => {
      const guard = overlapTest.frame.getInputTargetBlock('DO');
      if (guard.data !== 'jcreatepp.template.continuation') throw Error('continuation placeholder missing');
      if (guard.getInputTargetBlock('CONDITION').getFieldValue('FLAG_NAME') !== '動作中') throw Error('unexpected flag name');
      const motion = Blockly.serialization.blocks.append({
        type:'jcreatepp_continuous_rotation',fields:{AXIS:'Y'},
        inputs:{SPEED:{shadow:{type:'math_number',fields:{NUM:90}}}},
      }, workspace);
      guard.getInput('DO').connection.connect(motion.previousConnection);
      window.generateCode();
      document.querySelector('#tabPreview').click();
    })()`);
    await until(() => evaluate("!!document.querySelector('[data-ev=interact]')"), 'the preview interaction');
    const angle = () => evaluate(`document.querySelector('#pvPanel-state')?.textContent
      .match(/角度 \\([^)]+\\)/)?.[0] ?? ''`);
    const before = await until(angle, 'the initial preview angle');
    assert.equal(before, '角度 (0.00, 0.00, 0.00)');
    await evaluate("document.querySelector('[data-ev=interact]').click(); document.querySelector('[data-act=play]').click()");
    await until(async () => {
      const after = await angle();
      return after && after !== before;
    }, 'rotation after the preview click');
    await evaluate(`(() => {
      document.querySelector('#tabCode').click();
      overlapTest.reset();
      workspace.setScale(1);
      workspace.scroll(0,0);
      Blockly.serialization.blocks.append({
        type:'jcreatepp_on_update',x:310,y:280,
        inputs:{DO:{block:{type:'jcreatepp_set_rotation',id:'fixed-angle'}}},
      }, workspace);
      window.conflictFrame = Blockly.serialization.blocks.append({
        type:'jcreatepp_on_update',x:450,y:180,
        inputs:{DO:{block:{type:'jcreatepp_continuous_rotation'}}},
      }, workspace);
    })()`);
    await delay(100);
    const conflictDrop = await evaluate('overlapTest.points(conflictFrame, 0, 50)');
    const conflictHit = await evaluate(`document.elementFromPoint(${conflictDrop.from.x},${conflictDrop.from.y})?.outerHTML.slice(0,200)`);
    await drag(conflictDrop);
    try {
      await until(() => evaluate("!!overlapTest.button('関連ブロックを見る')"), 'the conflict link');
    } catch (error) {
      const detail = await evaluate(`({
        assist:document.querySelector('#motionAssist').textContent,
        frame:conflictFrame.getRelativeToSurfaceXY(),
        parent:conflictFrame.getParent()?.type,
        click:overlapTest.click.getRelativeToSurfaceXY(),
        errors:document.querySelector('#errorMessages').textContent,
      })`);
      throw new Error(error.message + ': ' + JSON.stringify({ conflictDrop, conflictHit, detail }));
    }
    assert.equal(await evaluate(proposal), false, 'a conflicting repair cannot be applied');
    await evaluate(`(() => {
      const center = workspace.centerOnBlock.bind(workspace);
      workspace.centerOnBlock = id => { window.focusedConflict = id; center(id); };
      overlapTest.button('関連ブロックを見る').click();
    })()`);
    assert.equal(await evaluate('focusedConflict'), 'fixed-angle');
    await evaluate(`(() => {
      overlapTest.reset(); workspace.setScale(1); workspace.scroll(0,0);
      overlapTest.click.moveBy(550, 0);
      window.wideFrame = Blockly.serialization.blocks.append({
        type:'jcreatepp_on_update',x:400,y:180,
        inputs:{DO:{block:{type:'jcreatepp_send_message_to_item',fields:{ITEM_NAME:'target',MESSAGE:'W'.repeat(14)}}}},
      },workspace);
    })()`);
    await delay(100);
    const wideDrop = await evaluate(`(() => {
      const block = wideFrame;
      const click = overlapTest.click;
      const mouth = click.getInput('DO').connection.getOffsetInBlock();
      const header = block.getInput('DO').connection.getOffsetInBlock().y;
      const bounds = block.getBoundingRectangle();
      return {from:overlapTest.point(block,15,17),
        to:overlapTest.point(click,mouth.x+25-(bounds.right-bounds.left),mouth.y+27-header/2)};
    })()`);
    await drag(wideDrop);
    await until(() => evaluate('wideFrame.getRelativeToSurfaceXY().y !== 180'), 'the wide event drop');
    await delay(100);
    assert.equal(await evaluate(proposal), false, 'the far edge of a wide block is not its leading header');
    await evaluate(`(() => {
      overlapTest.reset(); workspace.setScale(1); workspace.scroll(0,0);
      overlapTest.click.dispose();
      overlapTest.click = Blockly.serialization.blocks.append({
        type:'jcreatepp_on_receive',fields:{MESSAGE:'open'},x:80,y:80,
      },workspace);
      window.receiveFrame = Blockly.serialization.blocks.append({
        type:'jcreatepp_on_update',x:450,y:180,
        inputs:{DO:{block:{type:'jcreatepp_continuous_rotation'}}},
      },workspace);
    })()`);
    await delay(100);
    await drag(await evaluate('overlapTest.points(receiveFrame, 0, 50)'));
    await until(() => evaluate("!!overlapTest.button('イベントで開始（おすすめ）')"), 'a receive-triggered proposal');
    await evaluate("overlapTest.button('イベントで開始（おすすめ）').click()");
    assert.equal(await evaluate(`workspace.getBlockById(overlapTest.click.id).getInputTargetBlock('DO').type`),
      'jcreatepp_set_flag');
    console.log('Overlap checks passed: native drag, wider tolerance, dismissal, zoom/pan, layout and Undo/Redo, preview and conflict navigation.');
  } catch (error) {
    if (chromeErrors) console.error(chromeErrors.trim());
    throw error;
  } finally {
    if (socket?.readyState === WebSocket.OPEN) {
      send('Browser.close', {}).catch(() => {});
      await Promise.race([exited, delay(1200)]);
      socket.close();
    }
    if (!chrome.killed && chrome.exitCode === null) chrome.kill();
    const resolved = await fs.realpath(profile);
    if (resolved === profile && path.dirname(resolved) === temp)
      await fs.rm(resolved, { recursive: true, force: true, maxRetries: 4, retryDelay: 100 });
  }
}

run().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
