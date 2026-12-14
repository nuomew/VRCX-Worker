function download(blob, name) {
    const link = document.createElement('a');
    link.download = name;
    link.href = URL.createObjectURL(blob);
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 60000);
}
async function readPhoto(photo, signal) {
    // Use the authenticated same-origin stream even when B2 previews use signed redirects.
    const url = photo.storage === 'B2' ? photo.url + '?proxy=1' : photo.url;
    const response = await fetch(url, { signal, credentials: 'same-origin', redirect: 'error' });
    if (!response.ok) throw new Error('照片读取失败');
    const blob = await response.blob();
    if (!['image/png', 'image/jpeg', 'image/webp'].includes(blob.type)) throw new Error('无法识别的图片');
    return blob;
}
export async function downloadPhoto(photo, signal) {
    const blob = await readPhoto(photo, signal);
    if (!signal.aborted) download(blob, photo.day + '-' + photo.id + '.' + blob.type.split('/')[1]);
}

// Re-encode only visible pixels. VRChat PNG metadata can include player and room IDs.
async function renderPhoto(photo, signal) {
    const bitmap = await createImageBitmap(await readPhoto(photo, signal));
    try {
        const canvas = document.createElement('canvas');
        canvas.width = 800;
        canvas.height = 440;
        const scale = Math.max(800 / bitmap.width, 440 / bitmap.height);
        const w = bitmap.width * scale,
            h = bitmap.height * scale;
        canvas.getContext('2d').drawImage(bitmap, (800 - w) / 2, (440 - h) / 2, w, h);
        return canvas;
    } finally {
        bitmap.close();
    }
}
function poster({ title, range, sections }, images) {
    const canvas = document.createElement('canvas');
    canvas.width = 960;
    canvas.height = 255 + sections.reduce((n, [, items]) => n + 110 + items.length * 49, 0) + images.length * 464;
    const ctx = canvas.getContext('2d');
    ctx.fillStyle = '#fcf8f1';
    ctx.fillRect(0, 0, canvas.width, canvas.height);
    ctx.fillStyle = '#412e42';
    ctx.fillRect(0, 0, 960, 200);
    ctx.fillStyle = 'white';
    ctx.font = 'bold 44px sans-serif';
    ctx.fillText(title, 80, 93, 800);
    ctx.font = '26px sans-serif';
    ctx.fillText(range, 80, 148);
    let y = 222;
    for (const [i, [name, lines]] of sections.entries()) {
        ctx.fillStyle = '#a84227';
        ctx.font = 'bold 32px sans-serif';
        ctx.fillText('0' + (i + 1) + '  ' + name, 80, y + 55);
        y += 90;
        ctx.font = '27px sans-serif';
        ctx.fillStyle = '#322834';
        for (const line of lines) {
            ctx.fillText(line, 80, y + 21, 800);
            y += 49;
        }
        if (i === 5)
            for (const img of images) {
                ctx.drawImage(img, 80, y);
                y += 464;
            }
        y += 20;
    }
    return new Promise((resolve, reject) =>
        canvas.toBlob((blob) => (blob ? resolve(blob) : reject(new Error('长图生成失败'))))
    );
}
export async function exportRecap(report, format, signal) {
    const images = [];
    for (const photo of report.photos) images.push(await renderPhoto(photo, signal));
    if (signal.aborted) return;
    if (format === 0) {
        const blob = await poster(report, images);
        if (!signal.aborted) download(blob, report.title + '.png');
        return;
    }
    const doc = document.implementation.createHTMLDocument(report.title);
    doc.documentElement.lang = 'zh-CN';
    function add(parent, tag, content = '') {
        const node = doc.createElement(tag);
        node.textContent = content;
        parent.append(node);
        return node;
    }
    add(doc.head, 'meta').setAttribute('charset', 'utf-8');
    const viewport = add(doc.head, 'meta');
    viewport.name = 'viewport';
    viewport.content = 'width=device-width, initial-scale=1';
    add(
        doc.head,
        'style',
        'body{background:#fcf8f1;color:#372433;font:17px/1.7 system-ui;max-width:760px;margin:5vh auto;padding:0 5vw;overflow-wrap:anywhere}summary{font-size:1.2em;font-weight:bold;color:#a84227;cursor:pointer}details{border-top:1px solid #ded0c0;padding:16px 0}img{width:100%;border-radius:12px;break-inside:avoid}p{margin:.4em 0}@media print{body{margin:0;font-size:12pt}summary{break-after:avoid}}'
    );
    add(doc.body, 'h1', report.title);
    add(doc.body, 'p', report.range);
    for (const [i, [name, lines]] of report.sections.entries()) {
        const section = add(doc.body, 'details');
        section.open = true;
        add(section, 'summary', '0' + (i + 1) + '　' + name);
        for (const line of lines) add(section, 'p', line);
        if (i === 5) for (const img of images) add(section, 'img').src = img.toDataURL('image/jpeg', 0.86);
    }
    const html = '<!doctype html>' + doc.documentElement.outerHTML;
    if (format === 2) {
        download(new Blob([html], { type: 'text/html;charset=utf-8' }), report.title + '.html');
        return;
    }
    const frame = document.createElement('iframe');
    frame.style.cssText = 'position:fixed;left:-200vw;width:800px;height:1000px;border:none';
    frame.title = report.title;
    await new Promise((resolve, reject) => {
        frame.onload = () => {
            try {
                if (!signal.aborted) frame.contentWindow.print();
                resolve();
            } catch (error) {
                reject(error);
            } finally {
                setTimeout(() => frame.remove(), 1000);
            }
        };
        frame.srcdoc = html;
        document.body.append(frame);
    });
}
