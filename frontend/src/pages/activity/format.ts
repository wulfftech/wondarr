/**
 * `12.3 MB`, or an em dash when nothing usable arrived. The API sends the sizes as int64 that a
 * client may also read as a string, so both spellings are accepted.
 */
export function formatBytes(bytes: number | string | null | undefined): string {
  const value = typeof bytes === 'string' ? Number(bytes) : bytes;

  if (value === null || value === undefined || !Number.isFinite(value) || value < 0) {
    return '—';
  }

  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let scaled = value;
  let unit = 0;

  while (scaled >= 1024 && unit < units.length - 1) {
    scaled /= 1024;
    unit += 1;
  }

  const rounded = unit === 0 || scaled >= 10 ? Math.round(scaled) : Number(scaled.toFixed(1));

  return `${rounded} ${units[unit]}`;
}
