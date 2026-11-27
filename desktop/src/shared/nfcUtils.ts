const NFC_7BYTE_SEPARATED_RE = /^[0-9A-Fa-f]{2}(?:[:\-\s]+[0-9A-Fa-f]{2}){6}$/
const NFC_10BYTE_SEPARATED_RE = /^[0-9A-Fa-f]{2}(?:[:\-\s]+[0-9A-Fa-f]{2}){9}$/
const NFC_4BYTE_SEPARATED_RE = /^[0-9A-Fa-f]{2}(?:[:\-\s]+[0-9A-Fa-f]{2}){3}$/
const NFC_7BYTE_CONTIGUOUS_RE = /^04[0-9A-Fa-f]{12}$/

export function extractNfcSerialBytes(rawTag: string): number[] | null {
  const text = String(rawTag ?? '').trim()
  if (!text) return null

  if (
    NFC_7BYTE_SEPARATED_RE.test(text) ||
    NFC_10BYTE_SEPARATED_RE.test(text) ||
    NFC_4BYTE_SEPARATED_RE.test(text)
  ) {
    return text.split(/[:\-\s]+/).map((part) => parseInt(part, 16))
  }

  if (NFC_7BYTE_CONTIGUOUS_RE.test(text)) {
    const bytes: number[] = []
    for (let i = 0; i < 14; i += 2) {
      bytes.push(parseInt(text.slice(i, i + 2), 16))
    }
    return bytes
  }

  return null
}

export function isNfcToolsSerial(rawTag: string): boolean {
  return extractNfcSerialBytes(rawTag) !== null
}

export function normalizeTagId(rawTag: string): string {
  const text = String(rawTag ?? '').trim()
  const uidBytes = extractNfcSerialBytes(text)
  if (!uidBytes) return text

  let fiveBytes: number[]
  if (uidBytes.length === 7 || uidBytes.length === 10) {
    const [b0, b1, b2] = uidBytes
    const bcc = 0x88 ^ b0 ^ b1 ^ b2
    fiveBytes = [0x88, b0, b1, b2, bcc]
  } else if (uidBytes.length === 4) {
    const [b0, b1, b2, b3] = uidBytes
    const bcc = b0 ^ b1 ^ b2 ^ b3
    fiveBytes = [b0, b1, b2, b3, bcc]
  } else {
    return text
  }

  let num = 0n
  for (const byteVal of fiveBytes) {
    num = num * 256n + BigInt(byteVal)
  }
  return num.toString()
}
