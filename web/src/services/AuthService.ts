import type { UserInfo } from '@/types';
import HttpService from './HttpService';

/**
 * Service for authentication-related API calls.
 * Mirrors jasper's AuthService pattern.
 */
class AuthService {
  private httpService: HttpService;

  constructor(httpService: HttpService) {
    this.httpService = httpService;
  }

  /**
   * Fetches the current user's info from the backend.
   * Returns user info if authenticated, or triggers a 401 redirect via HttpService.
   */
  async getUserInfo(): Promise<UserInfo> {
    return await this.httpService.get<UserInfo>('api/auth/user');
  }

  /**
   * Checks authentication status without triggering a redirect.
   * Used for non-protected pages (e.g., landing page) to show/hide UI elements,
   * and by the idle-timeout composable to learn the configured idle timeout.
   */
  async getAuthStatus(): Promise<{
    isAuthenticated: boolean;
    name: string | null;
    idleTimeoutSeconds?: number;
  }> {
    return await this.httpService.get('api/auth/status');
  }

  /**
   * Signs out of the API session (POST, CSRF-protected) and returns the
   * Keycloak logout URL the browser should navigate to.
   */
  async logout(): Promise<string> {
    const { logoutUrl } = await this.httpService.post<{ logoutUrl: string }>(
      'api/auth/logout'
    );
    return logoutUrl;
  }
}

export default AuthService;
