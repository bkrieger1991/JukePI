namespace JukePI.WebApp.Auth;

/// <summary>
/// Centralized German user-facing strings for local and OIDC authentication flows.
/// </summary>
public static class AuthUiStrings
{
    public const string OidcNotConfiguredTitle = "Anmeldung nicht konfiguriert";
    public const string OidcNotConfiguredDetail =
        "OIDC ist auf diesem Server noch nicht konfiguriert (Auth:Oidc:Authority / Auth:Oidc:ClientId fehlen).";

    public const string SetupPageTitle = "Ersteinrichtung – JukePI";
    public const string SetupHeading = "JukePI einrichten";
    public const string SetupIntro =
        "Erstelle jetzt das erste Eltern- und Administrator-Konto sowie deinen Haushalt.";
    public const string SetupAlreadyCompleted =
        "Die Ersteinrichtung wurde bereits abgeschlossen. Bitte melde dich an.";
    public const string StartSetupButton = "Ersteinrichtung starten";

    public const string LoginPageTitle = "Anmelden – JukePI";
    public const string LoginHeading = "Anmelden";
    public const string LoginIntro =
        "Melde dich mit deinem JukePI-Konto an, um Mediathek, Boxen, Wecker und Durchsagen zu verwalten.";
    public const string LoginButton = "Anmelden";
    public const string RegisterLinkText = "Neues Konto registrieren";

    public const string RegisterPageTitle = "Konto erstellen – JukePI";
    public const string RegisterHeading = "Konto erstellen";
    public const string RegisterInviteIntro =
        "Erstelle ein lokales Konto, um der Einladung in den Haushalt beizutreten.";
    public const string RegisterPublicIntro =
        "Erstelle ein neues lokales JukePI-Konto.";
    public const string RegisterDisabledNotice =
        "Die freie Registrierung ist deaktiviert. Bitte nutze einen Einladungslink von einem Haushalts-Mitglied.";
    public const string RegisterButton = "Konto erstellen";
    public const string BackToLoginLink = "Zurück zur Anmeldung";

    public const string FieldUsernameOrEmail = "E-Mail oder Benutzername";
    public const string FieldDisplayName = "Anzeigename";
    public const string FieldHouseholdName = "Haushaltsname";
    public const string FieldPassword = "Passwort";
    public const string FieldPasswordConfirm = "Passwort bestätigen";

    public const string InvalidCredentials = "Benutzername oder Passwort ist ungültig.";
    public const string AccountLocked =
        "Zu viele fehlgeschlagene Anmeldeversuche. Bitte versuche es später erneut.";
    public const string UsernameRequired = "Bitte gib eine E-Mail-Adresse oder einen Benutzernamen ein.";
    public const string UsernameTooLong = "Der Benutzername darf maximal 320 Zeichen lang sein.";
    public const string PasswordMismatch = "Die beiden Passwörter stimmen nicht überein.";
    public const string UsernameAlreadyExists = "Ein Konto mit diesem Benutzernamen existiert bereits.";
    public const string RegistrationNotAllowed =
        "Registrierung ist nicht erlaubt. Bitte nutze einen gültigen Einladungslink.";
    public const string InvalidInvite = "Der Einladungslink ist ungültig oder abgelaufen.";
    public const string InvalidCsrfToken =
        "Sicherheitsprüfung (CSRF) fehlgeschlagen. Bitte lade die Seite neu und versuche es erneut.";

    public const string CurrentPasswordInvalid = "Das aktuelle Passwort ist nicht korrekt.";
    public const string PasswordChangedSuccess = "Das Passwort wurde erfolgreich geändert.";
    public const string AdminResetSuccess = "Das Passwort wurde zurückgesetzt.";
    public const string AdminResetForbidden = "Du hast keine Berechtigung, dieses Passwort zurückzusetzen.";
    public const string UserNotFound = "Das ausgewählte Benutzerkonto wurde nicht gefunden.";

    public static string PasswordTooShort(int minLength)
        => $"Das Passwort muss mindestens {minLength} Zeichen lang sein.";
}
