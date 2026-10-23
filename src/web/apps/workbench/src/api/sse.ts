import { API_BASE } from "../env.ts";
import { authorizationHeader } from "../auth/auth.ts";
import { HttpError } from "./client.ts";
import type { ApiError, ChatToolCall, ChatTurnRequest, ChatTurnResult, UploadStatusView } from "./types.ts";

export type UploadEvent = { event: "progress"; data: UploadStatusView } | { event: "end"; data: { status: string } };

/**
 * Server-Sent Events over fetch. EventSource cannot send an Authorization header (or POST a body), so this parses the
 * stream itself; the same code reads the mock streams (MSW) and the live Function App. Return true from onEvent to stop.
 */
async function readEvents(res: Response, onEvent: (event: string, data: string) => boolean | void): Promise<void> {
  if (!res.body) throw new Error("no response body");
  const reader = res.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  for (;;) {
    const { done, value } = await reader.read();
    if (done) return;
    buffer += decoder.decode(value, { stream: true });
    let i: number;
    while ((i = buffer.indexOf("\n\n")) >= 0) {
      const block = buffer.slice(0, i);
      buffer = buffer.slice(i + 2);
      const event = /^event: (.*)$/m.exec(block)?.[1] ?? "message";
      const data = block.split("\n").filter((l) => l.startsWith("data: ")).map((l) => l.slice(6)).join("\n");
      if (data && onEvent(event, data) === true) {
        await reader.cancel();
        return;
      }
    }
  }
}

/** GET /uploads/{id}/events. The stream closes after ~200 s on the host; the caller falls back to polling /status. */
export async function readUploadEvents(uploadId: string, onEvent: (e: UploadEvent) => void, signal: AbortSignal): Promise<void> {
  const res = await fetch(`${API_BASE}/uploads/${encodeURIComponent(uploadId)}/events`, {
    headers: { ...(await authorizationHeader()), Accept: "text/event-stream" },
    signal,
  });
  if (!res.ok) throw new Error(`events: HTTP ${res.status}`);
  await readEvents(res, (event, data) => {
    if (event === "progress" || event === "end") onEvent({ event, data: JSON.parse(data) } as UploadEvent);
    return event === "end";
  });
}

export type ChatEvent =
  | { event: "tool"; data: ChatToolCall }
  | { event: "delta"; data: { text: string } }
  | { event: "final"; data: ChatTurnResult }
  | { event: "error"; data: ApiError };

/** POST /chat/turns as a stream: tool calls as they finish, answer text as it is generated, then the final turn. */
export async function streamChatTurn(request: ChatTurnRequest, onEvent: (e: ChatEvent) => void, signal: AbortSignal): Promise<void> {
  const res = await fetch(`${API_BASE}/chat/turns`, {
    method: "POST",
    headers: { ...(await authorizationHeader()), Accept: "text/event-stream", "Content-Type": "application/json" },
    body: JSON.stringify(request),
    signal,
  });
  if (!res.ok) {
    let body: ApiError | null = null;
    try {
      body = (await res.json()) as ApiError;
    } catch {
      /* not JSON */
    }
    throw new HttpError(res.status, body);
  }

  await readEvents(res, (event, data) => {
    if (event === "tool" || event === "delta" || event === "final" || event === "error") onEvent({ event, data: JSON.parse(data) } as ChatEvent);
    return event === "final" || event === "error";
  });
}
