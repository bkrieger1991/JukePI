import { describe, expect, it } from 'vitest'
import {
  computeAlbumLoudness,
  computeReplayGainDb,
  dbtpToLinearPeak,
  formatReplayGainGain,
  formatReplayGainPeak,
  parseFfmpegEbur128Output
} from '../src/main/services/audioNormalizer'

describe('audioNormalizer', () => {
  it('parses FFmpeg ebur128 summary output', () => {
    const sample = `
[Parsed_ebur128_0 @ 000001] t: 10.0 M: -14.2 S: -14.5 I: -15.2 LUFS LRA: 3.1 LU
  Summary:

    Integrated loudness:
      I:         -14.5 LUFS
      Threshold: -25.1 LUFS

    True peak:
      Peak:       -1.2 dBFS
`
    const parsed = parseFfmpegEbur128Output(sample)
    expect(parsed).toEqual({ integratedLufs: -14.5, truePeakDbtp: -1.2 })
  })

  it('computes ReplayGain gain, linear peak, and album energy average', () => {
    expect(computeReplayGainDb(-14.5, -18.0)).toBe(-3.5)
    expect(formatReplayGainGain(-3.5)).toBe('-3.50 dB')
    expect(formatReplayGainGain(2.1)).toBe('+2.10 dB')

    const peak = dbtpToLinearPeak(-6.0206)
    expect(peak).toBeCloseTo(0.5, 3)
    expect(formatReplayGainPeak(peak)).toMatch(/^0\.500/)

    const alb = computeAlbumLoudness([
      { filePath: 'a.mp3', integratedLufs: -14, truePeakDbtp: -1, peakLinear: 0.89, trackGainDb: -4 },
      { filePath: 'b.mp3', integratedLufs: -18, truePeakDbtp: -3, peakLinear: 0.7, trackGainDb: 0 }
    ])
    expect(alb.albumPeak).toBe(0.89)
    expect(alb.albumLufs).toBeCloseTo(-15.56, 1)
  })
})
