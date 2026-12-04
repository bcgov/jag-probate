import axios, {
  AxiosError,
  AxiosHeaders,
  type AxiosAdapter,
  type InternalAxiosRequestConfig,
} from 'axios';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import HttpService, { CSRF_HEADER, clearCsrfToken } from './HttpService';

type Reply = {
  status: number;
  data?: unknown;
  headers?: Record<string, string>;
  delayMs?: number;
};

const originalAdapter = axios.defaults.adapter;
let requests: InternalAxiosRequestConfig[];
let replies: Record<string, Reply[]>;

function respond(config: InternalAxiosRequestConfig, reply: Reply) {
  const response = {
    data: reply.data,
    status: reply.status,
    statusText: '',
    headers: new AxiosHeaders(reply.headers ?? {}),
    config,
  };
  if (reply.status >= 400) {
    return Promise.reject(
      new AxiosError('failed', undefined, config, null, response)
    );
  }
  return Promise.resolve(response);
}

const adapter: AxiosAdapter = (config) => {
  requests.push(config);
  const key = `${config.method?.toUpperCase()} ${config.url}`;
  const queue = replies[key] ?? [];
  const reply = (queue.length > 1 ? queue.shift() : queue[0]) ?? {
    status: 200,
    data: {},
  };
  if (!reply.delayMs) return respond(config, reply);
  return new Promise((resolve) => setTimeout(resolve, reply.delayMs)).then(() =>
    respond(config, reply)
  );
};

const sentToken = (config: InternalAxiosRequestConfig) =>
  AxiosHeaders.from(config.headers).get(CSRF_HEADER);

describe('HttpService CSRF handling', () => {
  beforeEach(() => {
    clearCsrfToken();
    requests = [];
    replies = {
      'GET api/auth/csrf': [{ status: 200, data: { requestToken: 'tok-1' } }],
    };
    axios.defaults.adapter = adapter;
  });

  afterEach(() => {
    axios.defaults.adapter = originalAdapter;
  });

  it('adds the token to unsafe methods only and fetches it once', async () => {
    const service = new HttpService('/');
    const other = new HttpService('/');

    await service.get('api/data');
    await service.post('api/a', {});
    await service.put('api/b', {});
    await other.delete('api/c');

    expect(requests.every((r) => r.withXSRFToken === false)).toBe(true);
    const csrfCalls = requests.filter((r) => r.url === 'api/auth/csrf');
    expect(csrfCalls).toHaveLength(1);
    expect(sentToken(requests.find((r) => r.url === 'api/data')!)).toBeFalsy();
    for (const url of ['api/a', 'api/b', 'api/c']) {
      expect(sentToken(requests.find((r) => r.url === url)!)).toBe('tok-1');
    }
  });

  it('refreshes the token and retries once when the API rejects it', async () => {
    replies['GET api/auth/csrf'] = [
      { status: 200, data: { requestToken: 'stale' } },
      { status: 200, data: { requestToken: 'fresh' } },
    ];
    replies['POST api/a'] = [
      { status: 400, headers: { 'x-antiforgery-failed': 'true' } },
      { status: 200, data: { ok: true } },
    ];

    const result = await new HttpService('/').post('api/a', {});

    expect(result).toEqual({ ok: true });
    const posts = requests.filter((r) => r.url === 'api/a');
    expect(posts.map(sentToken)).toEqual(['stale', 'fresh']);
  });

  it('shares one refresh across staggered concurrent token failures', async () => {
    const rejected = {
      status: 400,
      headers: { 'x-antiforgery-failed': 'true' },
    };
    replies['GET api/auth/csrf'] = [
      { status: 200, data: { requestToken: 'stale' } },
      { status: 200, data: { requestToken: 'fresh' }, delayMs: 30 },
      { status: 200, data: { requestToken: 'competing' } },
    ];
    replies['POST api/a'] = [rejected, { status: 200 }];
    // api/b fails while the refresh started by api/a is still in flight.
    replies['POST api/b'] = [{ ...rejected, delayMs: 10 }, { status: 200 }];
    const service = new HttpService('/');

    await Promise.all([service.post('api/a', {}), service.post('api/b', {})]);

    expect(requests.filter((r) => r.url === 'api/auth/csrf')).toHaveLength(2);
    for (const url of ['api/a', 'api/b']) {
      const posts = requests.filter((r) => r.url === url);
      expect(posts.map(sentToken)).toEqual(['stale', 'fresh']);
    }
  });

  it('does not retry more than once or on ordinary 400s', async () => {
    replies['POST api/a'] = [
      { status: 400, headers: { 'x-antiforgery-failed': 'true' } },
    ];
    replies['POST api/b'] = [{ status: 400 }];
    const service = new HttpService('/');

    await expect(service.post('api/a', {})).rejects.toBeInstanceOf(AxiosError);
    await expect(service.post('api/b', {})).rejects.toBeInstanceOf(AxiosError);

    expect(requests.filter((r) => r.url === 'api/a')).toHaveLength(2);
    expect(requests.filter((r) => r.url === 'api/b')).toHaveLength(1);
  });

  it('sends the request without a token when the user is not signed in', async () => {
    replies['GET api/auth/csrf'] = [{ status: 401 }];

    await new HttpService('/').post('api/auth/logout');

    const logout = requests.find((r) => r.url === 'api/auth/logout')!;
    expect(sentToken(logout)).toBeFalsy();
  });
});

describe('logoutAndRedirect', () => {
  beforeEach(() => {
    vi.stubGlobal('location', { href: '' });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('navigates to the Keycloak logout URL returned by the API', async () => {
    const { logoutAndRedirect } = await import('./logout');
    const authService = {
      logout: vi.fn().mockResolvedValue('https://kc.example/logout'),
    };

    await logoutAndRedirect(authService as never);

    expect(globalThis.location.href).toBe('https://kc.example/logout');
  });

  it('falls back to the app root when the API call fails', async () => {
    const { logoutAndRedirect } = await import('./logout');
    const authService = { logout: vi.fn().mockRejectedValue(new Error('x')) };

    await logoutAndRedirect(authService as never);

    expect(globalThis.location.href).toBe(import.meta.env.BASE_URL);
  });
});
