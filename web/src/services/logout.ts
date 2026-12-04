import AuthService from './AuthService';
import HttpService, { clearCsrfToken } from './HttpService';

/**
 * Ends the API session, then sends the browser to Keycloak to end the SSO
 * session. If the API call fails the browser returns to the app root, where
 * the auth status reflects whether the session is still active.
 */
export async function logoutAndRedirect(
  authService = new AuthService(new HttpService(import.meta.env.BASE_URL))
): Promise<void> {
  let target: string = import.meta.env.BASE_URL;
  try {
    target = (await authService.logout()) || target;
  } catch {
    // Fall through to the app root.
  } finally {
    clearCsrfToken();
  }
  globalThis.location.href = target;
}
