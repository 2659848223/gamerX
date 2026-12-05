export type Mode = 'split' | 'linux';
export type Driver = 'mock' | 'native';

export interface Telemetry {
  mode: Mode;
  backend: Driver;
  state: string;
  thought: string | null;
  keys: string[];
  dx: number;
  dy: number;
  wheel: number;
  rtt_ms: number | null;
  inference_ms: number | null;
  hud_visible: boolean;
  error: string | null;
  preview: boolean;
}

export interface Deployment {
  id: string;
  state: 'pending' | 'running' | 'succeeded' | 'failed';
  logs: string[];
  webui_url?: string | null;
  error?: string | null;
}

export interface Preflight {
  checks: Array<{ name: string; passed: boolean; detail: string }>;
}

export type ServerEvent =
  | { type: 'telemetry'; data: Telemetry }
  | { type: 'deployment'; data: Deployment[] };

export const INITIAL_TELEMETRY: Telemetry = {
  mode: 'split', backend: 'mock', state: 'IDLE', thought: null,
  keys: [], dx: 0, dy: 0, wheel: 0, rtt_ms: null, inference_ms: null,
  hud_visible: true, error: null, preview: false,
};

const TOKEN_KEY = 'lumine-pilot-console-token';
const fragment = new URLSearchParams(location.hash.slice(1));
const suppliedToken = fragment.get('token');
if (suppliedToken) {
  sessionStorage.setItem(TOKEN_KEY, suppliedToken);
  fragment.delete('token');
  const rest = fragment.size ? `#${fragment}` : '';
  history.replaceState(history.state, '', `${location.pathname}${location.search}${rest}`);
}
const token = sessionStorage.getItem(TOKEN_KEY);
export const attachedConsole = Boolean(token);

async function errorMessage(response: Response): Promise<string> {
  try {
    const body: unknown = await response.json();
    if (body && typeof body === 'object' && 'detail' in body && typeof body.detail === 'string') {
      return body.detail;
    }
  } catch {
    return `请求失败（HTTP ${response.status}）`;
  }
  return `请求失败（HTTP ${response.status}）`;
}

export async function apiFetch(path: string, options: RequestInit = {}): Promise<Response> {
  const url = new URL(path, location.origin);
  if (url.origin !== location.origin || !url.pathname.startsWith('/api/')) {
    throw new Error('控制台服务地址无效');
  }
  const headers = new Headers(options.headers);
  if (token) headers.set('Authorization', `Bearer ${token}`);
  const response = await fetch(url, { ...options, headers, redirect: 'error' });
  if (!response.ok) throw new Error(await errorMessage(response));
  return response;
}

export async function api<T = void>(path: string, method = 'GET', data?: unknown, signal?: AbortSignal): Promise<T> {
  const hasBody = data !== undefined;
  const response = await apiFetch(path, {
    method, signal,
    headers: hasBody ? { 'Content-Type': 'application/json' } : undefined,
    body: hasBody ? JSON.stringify(data) : undefined,
  });
  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

export function connectEvents(): WebSocket {
  const url = new URL('/api/ws', location.href);
  url.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
  return new WebSocket(url, token ? ['lumine', `token.${token}`] : ['lumine']);
}

export function describeError(error: unknown): string {
  return error instanceof Error ? error.message : '操作失败';
}
