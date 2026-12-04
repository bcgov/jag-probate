import axios, {
  type AxiosError,
  type AxiosInstance,
  type AxiosResponse,
  type InternalAxiosRequestConfig,
} from 'axios';

export const CSRF_HEADER = 'X-XSRF-TOKEN';
const CSRF_FAILURE_HEADER = 'x-antiforgery-failed';
const CSRF_TOKEN_URL = 'api/auth/csrf';
const UNSAFE_METHODS = new Set(['post', 'put', 'patch', 'delete']);

type RetriableConfig = InternalAxiosRequestConfig & { _csrfRetried?: boolean };

// Shared by every HttpService instance: they all talk to the same API session.
let csrfTokenPromise: Promise<string | null> | null = null;
// Resolved value of csrfTokenPromise; undefined while a fetch is in flight.
let cachedCsrfToken: string | undefined;

/** Forget the cached anti-forgery token (on logout or 401). */
export function clearCsrfToken() {
  csrfTokenPromise = null;
  cachedCsrfToken = undefined;
}

/**
 * Drop the cache only if it still holds the rejected token. A refresh already
 * started (or finished) by another failed request is reused, so concurrent
 * failures cannot mint competing cookie/token pairs.
 */
function invalidateRejectedCsrfToken(rejected: string | null) {
  if (cachedCsrfToken !== undefined && cachedCsrfToken === rejected) {
    clearCsrfToken();
  }
}

/**
 * Centralized HTTP service with interceptors for auth error handling.
 * Follows the same pattern as jasper's HttpService.
 */
class HttpService {
  private axiosInstance: AxiosInstance;

  constructor(baseURL: string) {
    // withXSRFToken: false stops Axios copying a readable XSRF-TOKEN cookie
    // (settable by sibling subdomains) over the header we attach ourselves.
    this.axiosInstance = axios.create({ baseURL, withXSRFToken: false });

    this.axiosInstance.interceptors.request.use((config) =>
      this.attachCsrfToken(config)
    );
    this.axiosInstance.interceptors.response.use(
      (response) => response,
      (error) => this.handleError(error)
    );
  }

  private getCsrfToken(): Promise<string | null> {
    if (!csrfTokenPromise) {
      cachedCsrfToken = undefined;
      const fetch: Promise<string | null> = this.axiosInstance
        .get<{ requestToken: string }>(CSRF_TOKEN_URL)
        .then((response) => response.data.requestToken)
        // Anonymous callers (e.g. logout after the session expired) get 401 here;
        // send the request without a token and let the API decide.
        .catch(() => null);
      csrfTokenPromise = fetch;
      void fetch.then((token) => {
        if (csrfTokenPromise !== fetch) return;
        if (token === null) csrfTokenPromise = null;
        else cachedCsrfToken = token;
      });
    }
    return csrfTokenPromise;
  }

  private async attachCsrfToken(config: InternalAxiosRequestConfig) {
    if (!UNSAFE_METHODS.has((config.method ?? 'get').toLowerCase())) {
      return config;
    }
    const token = await this.getCsrfToken();
    if (token) {
      config.headers.set(CSRF_HEADER, token);
    } else {
      config.headers.delete(CSRF_HEADER);
    }
    return config;
  }

  private handleError(error: AxiosError) {
    const status = error.response?.status;
    const config = error.config as RetriableConfig | undefined;

    if (status === 401) {
      clearCsrfToken();
    } else if (
      status === 400 &&
      error.response?.headers?.[CSRF_FAILURE_HEADER] &&
      config &&
      !config._csrfRetried
    ) {
      // Token was rejected (e.g. antiforgery cookie lost): refresh once and retry.
      const rejected = config.headers?.get(CSRF_HEADER);
      invalidateRejectedCsrfToken(
        typeof rejected === 'string' ? rejected : null
      );
      config._csrfRetried = true;
      return this.axiosInstance.request(config);
    }

    // Let the caller (e.g. auth guard) handle 401s with proper redirect logic.
    // This ensures the correct destination URL is used as returnUrl.
    return Promise.reject(error);
  }

  async get<T>(url: string): Promise<T> {
    const response: AxiosResponse<T> = await this.axiosInstance.get(url);
    return response.data;
  }

  async post<T>(url: string, data?: any): Promise<T> {
    const response: AxiosResponse<T> = await this.axiosInstance.post(url, data);
    return response.data;
  }

  async postBlob(url: string, data?: any): Promise<Blob> {
    const response = await this.axiosInstance.post(url, data, {
      responseType: 'blob',
    });
    return response.data;
  }

  async put<T>(url: string, data?: any): Promise<T> {
    const response: AxiosResponse<T> = await this.axiosInstance.put(url, data);
    return response.data;
  }

  async delete<T>(url: string): Promise<T> {
    const response: AxiosResponse<T> = await this.axiosInstance.delete(url);
    return response.data;
  }
}

export default HttpService;
