// Official custom-element events use detail=[fileList, source]. Do not invent host paths.
export function normalizeSelection(detail) {
  let files = Array.isArray(detail) ? detail[0] : detail;
  if (typeof files === 'string') files = JSON.parse(files);
  const file = Array.isArray(files) ? files[0] : files;
  if (!file || typeof file.filename !== 'string' || !file.filename || file.type === 'directory') {
    throw new Error('请选择音视频文件。');
  }
  const result = { filename: file.filename };
  for (const key of ['realPath', 'owner', 'webdavUrl']) {
    if (file[key] != null && typeof file[key] !== 'string') throw new Error('文件选择结果格式不正确。');
    if (file[key]) result[key] = file[key];
  }
  return result;
}

export function isPickerMessage(event, picker, applicationOrigin) {
  const frame = picker?.shadowRoot?.querySelector('iframe');
  if (!frame || !event.data || typeof event.data !== 'object') return false;
  let origin;
  try { origin = new URL(frame.src).origin; } catch { return false; }
  return event.source === frame.contentWindow && event.origin === origin && event.data.origin === applicationOrigin;
}
