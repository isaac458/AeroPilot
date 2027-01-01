/* AeroPilot bridge: runs cube commands written by AeroPilot to
   %APPDATA%/AeroPilot/blockbench/command.json and answers in result.json. */
(function () {
  let timer = null;
  const load = (m) => (typeof requireNativeModule === 'function' ? requireNativeModule(m) : require(m));

  function triple(text, fallback) {
    if (!text) return fallback;
    const v = String(text).split(/[ ,]+/).filter(Boolean).map(Number);
    return v.length === 3 && v.every(Number.isFinite) ? v : null;
  }

  function run(c) {
    if (!Project) return 'failed: open a model in Blockbench first';
    if (c.action === 'list') {
      return 'done: cubes: ' + (Cube.all.map((q) => q.name).join(', ') || 'none');
    }
    if (c.action === 'add_cube') {
      const from = triple(c.position, [0, 0, 0]);
      const size = triple(c.size, [1, 1, 1]);
      if (!from || !size) return 'failed: position and size need three numbers';
      Undo.initEdit({ outliner: true, elements: [] });
      const cube = new Cube({
        name: c.name || 'cube',
        from: from,
        to: from.map((v, i) => v + size[i]),
      }).init();
      Undo.finishEdit('AeroPilot add cube', { outliner: true, elements: [cube] });
      Canvas.updateAll();
      return 'done: added cube ' + cube.name;
    }
    if (c.action === 'edit_cube') {
      const found = Cube.all.filter((q) => q.name === c.name);
      if (found.length !== 1) return 'failed: need exactly one cube named ' + c.name;
      const cube = found[0];
      const oldSize = cube.to.map((v, i) => v - cube.from[i]);
      const from = triple(c.position, cube.from.slice());
      const size = triple(c.size, oldSize);
      if (!from || !size) return 'failed: position and size need three numbers';
      Undo.initEdit({ elements: [cube] });
      cube.from.splice(0, 3, ...from);
      cube.to.splice(0, 3, ...from.map((v, i) => v + size[i]));
      Undo.finishEdit('AeroPilot edit cube');
      Canvas.updateAll();
      return 'done: changed cube ' + cube.name;
    }
    return 'failed: unknown action';
  }

  function poll() {
    const fs = load('fs');
    const path = load('path');
    const base = (typeof SystemInfo !== 'undefined' && SystemInfo.appdata_directory) || process.env.APPDATA;
    const folder = path.join(base, 'AeroPilot', 'blockbench');
    const file = path.join(folder, 'command.json');
    if (!fs.existsSync(file)) return;
    let command;
    let result;
    try {
      command = JSON.parse(fs.readFileSync(file, 'utf8'));
      fs.unlinkSync(file); // consume first: never run twice
      if (Date.now() - command.time > 10000) return;
      result = run(command);
    } catch (e) {
      result = 'failed: ' + e.message;
    }
    if (command) {
      fs.writeFileSync(path.join(folder, 'result.json'), JSON.stringify({ id: command.id, result }));
    }
  }

  Plugin.register('aeropilot', {
    title: 'AeroPilot Bridge',
    author: 'AeroPilot',
    description: 'Voice commands from AeroPilot',
    version: '1.0.0',
    variant: 'desktop',
    onload() { timer = setInterval(poll, 300); },
    onunload() { clearInterval(timer); },
  });
})();
