import { describe, it, expect } from 'vitest'
import { overallPercent, UPLOAD_SHARE } from '../services/api-client'
import { formatDuration, formatMs } from '../utils'

describe('overallPercent: one bar for upload and imposition', () => {
  it('fills the upload share, then the rest, and never goes back', () => {
    const steps = [
      overallPercent('upload', 0),
      overallPercent('upload', 50),
      overallPercent('upload', 100),
      overallPercent('processing', 0),
      overallPercent('processing', 10),
      overallPercent('processing', 90),
      overallPercent('processing', 100),
    ]
    expect(steps[0]).toBe(0)
    expect(steps[2]).toBe(UPLOAD_SHARE)
    expect(steps[3]).toBe(UPLOAD_SHARE)
    expect(steps[6]).toBe(100)
    for (let i = 1; i < steps.length; i++) expect(steps[i]).toBeGreaterThanOrEqual(steps[i - 1])
  })

  it('clamps out-of-range input', () => {
    expect(overallPercent('processing', 140)).toBe(100)
    expect(overallPercent('upload', -5)).toBe(0)
  })
})

describe('formatMs / formatDuration', () => {
  it('never shows a fast job as 0s', () => {
    expect(formatMs(300)).toBe('0.3s')
    expect(formatMs(4_480)).toBe('4.5s')
    expect(formatDuration('00:00:00.312')).toBe('0.3s')
  })

  it('uses whole seconds, minutes and hours for longer jobs', () => {
    expect(formatMs(12_400)).toBe('12s')
    expect(formatMs(125_000)).toBe('2m 05s')
    expect(formatMs(3_720_000)).toBe('1h 02m')
    expect(formatDuration('00:02:05.4')).toBe('2m 05s')
  })

  it('passes through what it cannot read', () => {
    expect(formatDuration('n/a')).toBe('n/a')
    expect(formatMs(Number.NaN)).toBe('–')
  })
})
