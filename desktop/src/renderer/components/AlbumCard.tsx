import { Badge, Box, Button, Card, Group, Image, Stack, Text } from '@mantine/core'
import { Disc3, Radio, Tag } from 'lucide-react'
import { useEffect, useState } from 'react'

interface AlbumCardProps {
  id: string
  titel: string
  interpret: string
  mediaType?: string
  audiobook?: boolean
  tagId?: string
  trackCount?: number
  stationCount?: number
  initialCoverUrl?: string | null
  fetchCoverFromBox?: boolean
  actions?: React.ReactNode
  onClick?: () => void
}

export function AlbumCard({
  id,
  titel,
  interpret,
  mediaType = 'album',
  audiobook = false,
  tagId = '',
  trackCount = 0,
  stationCount = 0,
  initialCoverUrl = null,
  fetchCoverFromBox = false,
  actions,
  onClick
}: AlbumCardProps) {
  const [coverSrc, setCoverSrc] = useState<string | null>(initialCoverUrl)

  useEffect(() => {
    setCoverSrc(initialCoverUrl)
  }, [initialCoverUrl])

  useEffect(() => {
    if (!fetchCoverFromBox || coverSrc) return
    let cancelled = false
    void window.jonibox.transport.getAlbumCoverDataUrl(id).then((dataUrl) => {
      if (!cancelled && dataUrl) setCoverSrc(dataUrl)
    })
    return () => {
      cancelled = true
    }
  }, [id, fetchCoverFromBox, coverSrc])

  const isRadio = mediaType === 'radio'
  const hasTag = Boolean(tagId.trim())

  return (
    <Card
      bg="#232A38"
      padding="sm"
      style={{ cursor: onClick ? 'pointer' : undefined }}
      onClick={onClick}
    >
      <Group align="flex-start" wrap="nowrap" gap="sm">
        <Box
          w={76}
          h={76}
          style={{
            borderRadius: 8,
            overflow: 'hidden',
            backgroundColor: '#1B202B',
            flexShrink: 0,
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center'
          }}
        >
          {coverSrc ? (
            <Image src={coverSrc} w={76} h={76} fit="cover" alt={titel} />
          ) : isRadio ? (
            <Radio size={28} color="#38BDF8" />
          ) : (
            <Disc3 size={28} color="#2B7DE9" />
          )}
        </Box>

        <Stack gap={4} style={{ flex: 1, minWidth: 0 }}>
          <Group justify="space-between" wrap="nowrap" gap="xs">
            <Text fw={600} size="sm" truncate>
              {titel}
            </Text>
            <Badge size="xs" variant="light" color={isRadio ? 'cyan' : audiobook ? 'grape' : 'blue'}>
              {isRadio ? 'Radio' : audiobook ? 'Hörbuch' : 'Album'}
            </Badge>
          </Group>

          <Text size="xs" c="dimmed" truncate>
            {interpret || 'Unbekannter Künstler'}
          </Text>

          <Group gap={6} mt={2} wrap="wrap">
            <Badge
              size="xs"
              variant="light"
              color={hasTag ? 'green' : 'orange'}
              leftSection={<Tag size={10} />}
            >
              {hasTag ? tagId : 'Ohne Kachel'}
            </Badge>
            <Badge size="xs" variant="outline" color="gray">
              {isRadio ? `${stationCount} Sender` : `${trackCount} Titel`}
            </Badge>
          </Group>
        </Stack>
      </Group>

      {actions && (
        <Group gap="xs" mt="sm" justify="flex-end" onClick={(e) => e.stopPropagation()}>
          {actions}
        </Group>
      )}
    </Card>
  )
}
