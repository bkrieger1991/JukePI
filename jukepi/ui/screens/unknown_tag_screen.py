"""Screen prompting parents with the UID of an unassigned NFC chip."""

import pygame


class UnknownTagScreen:
    """Displays the UID of a newly scanned NFC tile not yet linked to an album."""

    def draw(
        self,
        screen: pygame.Surface,
        fonts: dict[str, pygame.font.Font],
        tag_id: str,
    ) -> None:
        """Render the unassigned NFC tag ID card in German."""
        pygame.draw.rect(screen, (28, 34, 46), (100, 80, 600, 320), border_radius=20)
        t1 = fonts["huge"].render("Neuer NFC-Chip!", True, (255, 210, 50))
        t2 = fonts["med"].render("Kopiere diese ID in deine album.json:", True, (200, 215, 230))
        t3 = fonts["huge"].render(tag_id, True, (0, 200, 255))
        screen.blit(t1, (240, 120))
        screen.blit(t2, (180, 190))
        screen.blit(t3, (280, 250))
