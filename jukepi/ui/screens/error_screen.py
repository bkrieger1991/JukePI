"""Kid-friendly visual error screen."""

import pygame


class ErrorScreen:
    """Displays an illustrated, easy-to-understand error message in German."""

    def draw(
        self,
        screen: pygame.Surface,
        fonts: dict[str, pygame.font.Font],
        message: str,
    ) -> None:
        """Render a rounded card with a musical note icon and German error caption."""
        card_rect = pygame.Rect(80, 70, 640, 340)
        pygame.draw.rect(screen, (36, 28, 38), card_rect, border_radius=22)
        pygame.draw.rect(screen, (255, 110, 95), card_rect, width=2, border_radius=22)

        # Simple musical note illustration with a small band-aid accent
        pygame.draw.circle(screen, (0, 200, 255), (370, 185), 22)
        pygame.draw.rect(screen, (0, 200, 255), (384, 115, 10, 70), border_radius=4)
        pygame.draw.polygon(
            screen,
            (0, 200, 255),
            [(384, 115), (430, 128), (430, 146), (384, 133)],
        )
        pygame.draw.rect(screen, (255, 210, 140), (355, 175, 36, 12), border_radius=4)

        headline = fonts["title"].render("Hoppla! Etwas stimmt nicht.", True, (255, 195, 110))
        headline_rect = headline.get_rect(center=(400, 260))
        screen.blit(headline, headline_rect)

        detail_text = (message or "Bitte frage Mama oder Papa.").strip()[:52]
        detail = fonts["med"].render(detail_text, True, (220, 225, 235))
        detail_rect = detail.get_rect(center=(400, 315))
        screen.blit(detail, detail_rect)
