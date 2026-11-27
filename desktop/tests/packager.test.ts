import sharp from 'sharp'
import { describe, expect, it } from 'vitest'
import {
  buildAlbumSlug,
  buildSafeTrackStem,
  generateFallbackCoverImage,
  normalizeCoverImage
} from '../src/main/services/media/packager'

describe('packager', () => {
  it('builds filesystem-safe album slugs and track stems', () => {
    expect(buildAlbumSlug('Folge 1: Hexen', 'Bibi Blocksberg')).toBe(
      'Bibi Blocksberg - Folge 1 - Hexen'
    )
    expect(buildAlbumSlug('CON')).toBe('CON_album')
    expect(buildSafeTrackStem('01/02: Mein *Titel*?')).toBe('01-02 - Mein Titel')
  })

  it('normalizes cover images to square >= 500x500 JPEG and generates fallback covers', async () => {
    const rectPng = await sharp({
      create: { width: 400, height: 200, channels: 4, background: { r: 255, g: 0, b: 0, alpha: 0.5 } }
    })
      .png()
      .toBuffer()

    const norm = await normalizeCoverImage(rectPng)
    const meta = await sharp(norm).metadata()
    expect(meta.format).toBe('jpeg')
    expect(meta.width).toBe(600)
    expect(meta.height).toBe(600)

    const fallback = await generateFallbackCoverImage('Test Album', 'Test Artist')
    const fbMeta = await sharp(fallback).metadata()
    expect(fbMeta.format).toBe('jpeg')
    expect(fbMeta.width).toBe(600)
  })
})
