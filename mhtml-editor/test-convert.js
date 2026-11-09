// 独立测试：用 mhtml-to-html 转一个真实 mhtml，观察输出大小和资源是否内嵌
const fs = require('fs');
const path = require('path');
const os = require('os');

// 从命令行读输入路径
const inputPath = process.argv[2];
if (!inputPath) {
  console.error('用法: node test-convert.js <mhtml文件路径>');
  process.exit(1);
}

if (!fs.existsSync(inputPath)) {
  console.error('文件不存在:', inputPath);
  process.exit(1);
}

const inputSize = fs.statSync(inputPath).size;
console.log('[test] 输入 mhtml:', inputPath);
console.log('[test] 输入大小:', inputSize, '字节 (', (inputSize/1024).toFixed(1), 'KB )');

async function main() {
  // 尝试用库
  let mod;
  try {
    mod = require('mhtml-to-html');
    console.log('[test] require 成功，导出的 keys:', Object.keys(mod));
  } catch (e) {
    console.error('[test] require 失败:', e.message);
    process.exit(1);
  }

  // 根据它的 API 尝试转换
  // 常见 API：convert(input, options) 或 default(input)
  const outputPath = path.join(os.tmpdir(), 'test-convert-' + Date.now() + '.html');
  console.log('[test] 目标输出:', outputPath);

  try {
    let html;
    if (typeof mod.convert === 'function') {
      console.log('[test] 使用 mod.convert');
      html = await mod.convert(inputPath);
    } else if (typeof mod.default === 'function') {
      console.log('[test] 使用 mod.default');
      html = await mod.default(inputPath);
    } else if (typeof mod === 'function') {
      console.log('[test] 使用 mod 本身');
      html = await mod(inputPath);
    } else {
      // 打印全部 API 让我们看
      console.log('[test] 未知 API 形态，模块内容：');
      console.log(mod);
      process.exit(1);
    }

    if (typeof html === 'string') {
      fs.writeFileSync(outputPath, html, 'utf8');
    } else if (html && html.html) {
      fs.writeFileSync(outputPath, html.html, 'utf8');
    } else {
      console.log('[test] convert 返回值不是字符串，实际是:', typeof html, html && Object.keys(html));
      process.exit(1);
    }

    const outputSize = fs.statSync(outputPath).size;
    const content = fs.readFileSync(outputPath, 'utf8');
    const dataUrlCount = (content.match(/data:[^"']+;base64/g) || []).length;
    const externalImgCount = (content.match(/<img[^>]+src=["']https?:\/\//g) || []).length;
    const linkCssCount = (content.match(/<link[^>]+rel=["']stylesheet/g) || []).length;
    const inlineStyleCount = (content.match(/<style/g) || []).length;

    console.log('---');
    console.log('[test] 输出大小:', outputSize, '字节 (', (outputSize/1024).toFixed(1), 'KB )');
    console.log('[test] data URL 数量:', dataUrlCount, '(资源内嵌数)');
    console.log('[test] 外链图片 <img src="http..."> 数量:', externalImgCount);
    console.log('[test] 外链 <link rel=stylesheet> 数量:', linkCssCount);
    console.log('[test] 内嵌 <style> 数量:', inlineStyleCount);
    console.log('[test] 输出文件:', outputPath);
  } catch (e) {
    console.error('[test] 转换失败:', e.message);
    console.error(e.stack);
    process.exit(1);
  }
}

main();
