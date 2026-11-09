// 简易 MHTML 解析器：把 MIME 包解成 { html, resources }
// resources: Map<location, dataUrl>

function parseMhtml(buffer) {
  const text = buffer.toString('binary');
  const boundaryMatch = text.match(/boundary="?([^";\r\n]+)"?/i);
  if (!boundaryMatch) throw new Error('找不到 MIME boundary');
  const boundary = '--' + boundaryMatch[1];

  const parts = text.split(boundary).filter(p => p.trim() && !p.trim().startsWith('--'));
  const resources = new Map();
  let mainHtml = '';

  for (const part of parts) {
    const headerEnd = part.indexOf('\r\n\r\n');
    if (headerEnd === -1) continue;
    const headers = part.slice(0, headerEnd);
    let body = part.slice(headerEnd + 4);
    // 去掉尾部换行
    body = body.replace(/\r\n$/, '');

    const contentType = (headers.match(/Content-Type:\s*([^;\r\n]+)/i) || [])[1]?.trim().toLowerCase() || '';
    const encoding = (headers.match(/Content-Transfer-Encoding:\s*([^\r\n]+)/i) || [])[1]?.trim().toLowerCase() || '';
    const location = (headers.match(/Content-Location:\s*([^\r\n]+)/i) || [])[1]?.trim() || '';
    const contentId = (headers.match(/Content-ID:\s*<?([^>\r\n]+)>?/i) || [])[1]?.trim() || '';

    let decoded;
    if (encoding === 'base64') {
      decoded = Buffer.from(body.replace(/\s/g, ''), 'base64');
    } else if (encoding === 'quoted-printable') {
      decoded = Buffer.from(decodeQuotedPrintable(body), 'binary');
    } else {
      decoded = Buffer.from(body, 'binary');
    }

    if (contentType.startsWith('text/html') && !mainHtml) {
      mainHtml = decoded.toString('utf8');
    } else if (contentType && location) {
      const dataUrl = `data:${contentType};base64,${decoded.toString('base64')}`;
      resources.set(location, dataUrl);
      if (contentId) resources.set('cid:' + contentId, dataUrl);
    }
  }

  return { html: mainHtml, resources };
}

function decodeQuotedPrintable(str) {
  return str
    .replace(/=\r\n/g, '')
    .replace(/=([A-Fa-f0-9]{2})/g, (_, h) => String.fromCharCode(parseInt(h, 16)));
}

// 把 HTML 里的 src/href 引用替换成 data URL
function inlineResources(html, resources) {
  return html.replace(/(src|href)=(["'])([^"']+)\2/gi, (match, attr, quote, url) => {
    if (resources.has(url)) return `${attr}=${quote}${resources.get(url)}${quote}`;
    // 处理 cid: 引用
    if (url.startsWith('cid:') && resources.has(url)) return `${attr}=${quote}${resources.get(url)}${quote}`;
    return match;
  });
}

module.exports = { parseMhtml, inlineResources };
