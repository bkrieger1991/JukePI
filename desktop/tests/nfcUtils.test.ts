import { describe, expect, it } from 'vitest'
import { isNfcToolsSerial, normalizeTagId } from '../src/shared/nfcUtils'

describe('nfcUtils', () => {
  it('detects 7-byte, 10-byte, and 4-byte NFC serials', () => {
    expect(isNfcToolsSerial('04:A2:3B:5C:11:22:80')).toBe(true)
    expect(isNfcToolsSerial('04-A2-3B-5C-11-22-80')).toBe(true)
    expect(isNfcToolsSerial('04A23B5C112280')).toBe(true)
    expect(isNfcToolsSerial('AA:BB:CC:DD')).toBe(true)
    expect(isNfcToolsSerial('584191175012')).toBe(false)
    expect(isNfcToolsSerial('TAG_001')).toBe(false)
  })

  it('normalizes 7-byte NFC Tools serials to SimpleMFRC522 decimal ID', () => {
    // 0x88 ^ 0x04 ^ 0xA2 ^ 0x3B = 0x15 -> [0x88, 0x04, 0xA2, 0x3B, 0x15]
    // 0x8804A23B15 = 584193293077
    expect(normalizeTagId('04:A2:3B:5C:11:22:80')).toBe('584193293077')
    expect(normalizeTagId('04A23B5C112280')).toBe('584193293077')
  })

  it('normalizes 4-byte separated serials and passes decimal IDs through unchanged', () => {
    // 0x11 ^ 0x22 ^ 0x33 ^ 0x44 = 0x44 -> [0x11, 0x22, 0x33, 0x44, 0x44]
    expect(normalizeTagId('11:22:33:44')).toBe(String(0x1122334444n))
    expect(normalizeTagId('  584191175012  ')).toBe('584191175012')
    expect(normalizeTagId('TAG_001')).toBe('TAG_001')
  })
})
