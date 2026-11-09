const { app, BrowserWindow, ipcMain, dialog } = require('electron');
const path = require('path');
const fs = require('fs');
const os = require('os');
const { execFile } = require('child_process');
const { pathToFileURL } = require('url');

app.setPath('userData', path.join(__dirname, '.electron-user-data'));

const gotLock = app.requestSingleInstanceLock();
if (!gotLock) {
  app.quit();
  process.exit(0);
}

let mainWin;

function createWindow() {
  mainWin = new BrowserWindow({
    width: 1400,
    height: 900,
    webPreferences: {
      nodeIntegration: true,
      contextIsolation: false,
      webSecurity: false,
      allowRunningInsecureContent: true
    }
  });
  mainWin.loadFile('editor.html');
}

function convertMhtmlToHtml(inputPath) {
  return new Promise((resolve, reject) => {
    const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'mhtml-converted-'));
    const outputPath = path.join(tmpDir, 'converted.html');
    // 确保目录存在（有的 CLI 不会自动建）
    try { fs.mkdirSync(tmpDir, { recursive: true }); } catch {}
    const cli = path.join(__dirname, 'node_modules', '.bin', process.platform === 'win32' ? 'mhtml-to-html.cmd' : 'mhtml-to-html');

    // 手动拼命令，每个路径都显式加引号，避免 shell 展开时中文/空格散架
    const { exec } = require('child_process');
    const cmd = `"${cli}" "${inputPath}" --output "${outputPath}" --fetch-missing-resources`;
    console.log('[convert] cmd:', cmd);

    exec(cmd, {
      cwd: __dirname,
      windowsHide: true,
      timeout: 120000,
      maxBuffer: 20 * 1024 * 1024
    }, (err, stdout, stderr) => {
      console.log('[convert] stdout:', stdout);
      console.log('[convert] stderr:', stderr);
      if (err) {
        reject(new Error(
          'mhtml-to-html 转换失败：' + err.message +
          '\\nstdout:\\n' + (stdout || '') +
          '\\nstderr:\\n' + (stderr || '')
        ));
        return;
      }

      if (!fs.existsSync(outputPath)) {
        reject(new Error('mhtml-to-html 没有生成输出文件：' + outputPath));
        return;
      }

      const txt = fs.readFileSync(outputPath, 'utf8');
      const stat = fs.statSync(outputPath);

      const metrics = {
        size: stat.size,
        dataImage: (txt.match(/data:image/g) || []).length,
        dataCss: (txt.match(/data:text\/css/g) || []).length,
        style: (txt.match(/<style/gi) || []).length,
        link: (txt.match(/<link/gi) || []).length,
        cid: (txt.match(/cid:/gi) || []).length,
        http: (txt.match(/https?:\/\//gi) || []).length
      };

      resolve({
        outputPath,
        outputUrl: pathToFileURL(outputPath).href,
        tmpDir,
        metrics
      });
    });
  });
}

ipcMain.handle('open-mhtml', async () => {
  try {
    const result = await dialog.showOpenDialog({
      title: '打开 MHTML',
      filters: [{ name: 'MHTML', extensions: ['mht', 'mhtml'] }],
      properties: ['openFile']
    });

    if (result.canceled || !result.filePaths[0]) return null;

    const filePath = result.filePaths[0];
    const converted = await convertMhtmlToHtml(filePath);

    console.log('[open-mhtml] converted:', converted.outputPath);
    console.log('[open-mhtml] metrics:', JSON.stringify(converted.metrics));

    return {
      ok: true,
      path: filePath,
      title: path.basename(filePath),
      convertedHtmlPath: converted.outputPath,
      convertedHtmlUrl: converted.outputUrl,
      convertedDir: converted.tmpDir,
      metrics: converted.metrics
    };
  } catch (e) {
    return {
      ok: false,
      error: String(e && (e.stack || e.message) || e)
    };
  }
});

ipcMain.handle('save-html', async (_, html) => {
  const result = await dialog.showSaveDialog({
    title: '保存 HTML',
    defaultPath: 'edited.html',
    filters: [{ name: 'HTML', extensions: ['html'] }]
  });
  if (result.canceled || !result.filePath) return null;
  fs.writeFileSync(result.filePath, html, 'utf8');
  return result.filePath;
});

app.on('second-instance', () => {
  if (mainWin) {
    if (mainWin.isMinimized()) mainWin.restore();
    mainWin.focus();
  }
});

app.whenReady().then(createWindow);

app.on('window-all-closed', () => {
  if (process.platform !== 'darwin') app.quit();
});

app.on('activate', () => {
  if (BrowserWindow.getAllWindows().length === 0) createWindow();
});
