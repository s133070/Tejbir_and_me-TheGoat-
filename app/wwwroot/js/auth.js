// Inloggen en uitloggen via Keycloak (OpenID Connect, Authorization Code Flow met PKCE).
// Er staat hier geen enkel geheim: de client is "public", want een browser kan niets geheim houden.
import Keycloak from '../lib/keycloak-js/keycloak.js';

const keycloak = new Keycloak({
    url: location.origin + '/auth',   // Keycloak draait achter BunkerWeb op hetzelfde domein
    realm: 'Unbreakable_app',
    clientId: 'unbreakable-web',
});

const home = location.origin + '/';

// Bij het laden meteen inloggen (login-required): wie geen Keycloak-sessie heeft, gaat direct naar het loginscherm.
export async function initAuth() {
    return keycloak.init({
        onLoad: 'login-required',
        pkceMethod: 'S256',
        responseMode: 'query',      // de app gebruikt zelf het #-deel van de URL om te navigeren
        redirectUri: home,
        checkLoginIframe: false,
    });
}

export function isLoggedIn() {
    return keycloak.authenticated === true;
}

// De gebruikersnaam uit het token. De server haalt die zelf opnieuw uit het (gecontroleerde) token.
export function currentUser() {
    return isLoggedIn() ? keycloak.tokenParsed.preferred_username : null;
}

export function login() {
    return keycloak.login({ redirectUri: home });
}

export function logout() {
    return keycloak.logout({ redirectUri: home });
}

// Een geldig access token; vernieuwt het als het binnen 30 seconden vervalt.
export async function accessToken() {
    try {
        await keycloak.updateToken(30);
        return keycloak.token;
    } catch {
        // Sessie verlopen: opnieuw inloggen.
        await login();
        throw new Error('Je sessie is verlopen, log opnieuw in.');
    }
}
