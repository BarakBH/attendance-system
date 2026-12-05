// Display helpers. Zurich-local values are formatted by the server (ISO with offset); we only re-arrange
// their components, so the browser's own time zone and clock never influence what is shown.

const zonedPattern = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.\d+)?(Z|[+-]\d{2}:\d{2})$/

export interface ZurichParts {
  date: string // dd.MM.yyyy (Swiss convention)
  time: string // HH:mm:ss
  offset: string // UTC+01:00
  isoDate: string // yyyy-MM-dd, for comparisons
}

export function zurichParts(value: string): ZurichParts | null {
  const m = zonedPattern.exec(value)
  if (!m) return null
  const [, y, mo, d, h, mi, s, off] = m
  return {
    date: `${d}.${mo}.${y}`,
    time: `${h}:${mi}:${s}`,
    offset: off === 'Z' ? 'UTC' : `UTC${off}`,
    isoDate: `${y}-${mo}-${d}`,
  }
}

export function formatZurich(value: string): string {
  const p = zurichParts(value)
  return p ? `${p.date} ${p.time} (${p.offset})` : value
}

/** Duration from server-computed seconds (derived from UTC instants). */
export function formatDuration(seconds: number | null): string {
  if (seconds === null) return '—'
  const h = Math.floor(seconds / 3600)
  const m = Math.floor((seconds % 3600) / 60)
  const s = seconds % 60
  if (h > 0) return `${h} h ${String(m).padStart(2, '0')} min`
  if (m > 0) return `${m} min ${String(s).padStart(2, '0')} s`
  return `${s} s`
}

/** Worked time as hours and minutes (h:mm), rounded down to the minute; never converted to days. */
export function formatHoursMinutes(seconds: number): string {
  const h = Math.floor(seconds / 3600)
  const m = Math.floor((seconds % 3600) / 60)
  return `${h}:${String(m).padStart(2, '0')}`
}

/** Number of Zurich calendar days between clock-in and clock-out (for overnight shifts). */
export function dayDifference(clockInZurich: string, clockOutZurich: string | null): number {
  if (!clockOutZurich) return 0
  const a = zurichParts(clockInZurich)
  const b = zurichParts(clockOutZurich)
  if (!a || !b) return 0
  return Math.round((Date.parse(`${b.isoDate}T00:00:00Z`) - Date.parse(`${a.isoDate}T00:00:00Z`)) / 86_400_000)
}

export function fullName(person: { firstName: string; lastName: string }): string {
  return `${person.firstName} ${person.lastName}`
}
