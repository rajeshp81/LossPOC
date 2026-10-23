import { API_BASE } from "../env.ts";
import { authorizationHeader, useAuth } from "../auth/auth.ts";
import type { ApiError } from "./types.ts";

export class HttpError extends Error {
  constructor(public status: number, public body: ApiError | null) {
    super(body?.message ?? `HTTP ${status}`);
  }
}

async function request(path: string, init: RequestInit = {}): Promise<Response> {
  const headers = { ...(await authorizationHeader()), ...(init.headers as Record<string, string> | undefined) };
  const res = await fetch(`${API_BASE}${path}`, { ...init, headers });
  if (res.status === 401) useAuth.getState().signOut();
  if (!res.ok) {
    let body: ApiError | null = null;
    try {
      body = (await res.json()) as ApiError;
    } catch {
      /* not JSON */
    }
    throw new HttpError(res.status, body);
  }
  return res;
}

export async function getJson<T>(path: string, signal?: AbortSignal): Promise<T> {
  return (await (await request(path, { signal })).json()) as T;
}

/** The raw text, for canonical snapshots whose numbers must not be re-formatted. */
export async function getText(path: string, signal?: AbortSignal): Promise<string> {
  return (await request(path, { signal })).text();
}

export async function getBlob(path: string, signal?: AbortSignal): Promise<Blob> {
  return (await request(path, { signal })).blob();
}

export async function sendJson<T>(method: "POST" | "PUT", path: string, body: unknown): Promise<T> {
  const res = await request(path, { method, headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
  const text = await res.text();
  return (text ? JSON.parse(text) : null) as T;
}

export async function postForm<T>(path: string, form: FormData, idempotencyKey?: string): Promise<T> {
  const res = await request(path, { method: "POST", body: form, headers: idempotencyKey ? { "Idempotency-Key": idempotencyKey } : {} });
  return (await res.json()) as T;
}

export { request as rawRequest };
