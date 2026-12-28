export interface Env {
  LOGS_DB: D1Database;
  INGEST_TOKEN: string;
  ADMIN_TOKEN?: string;
}

const MAX_COMPRESSED_BYTES = 256 * 1024;
const MAX_DECOMPRESSED_BYTES = 1024 * 1024;

function json(data: unknown, status = 200): Response {
  return new Response(JSON.stringify(data), {
    status,
    headers: { "content-type": "application/json; charset=utf-8" },
  });
}

function timingSafeEqual(a: string, b: string): boolean {
  const enc = new TextEncoder();
  const ba = enc.encode(a);
  const bb = enc.encode(b);
  if (ba.length !== bb.length) return false;
  let diff = 0;
  for (let i = 0; i < ba.length; i++) diff |= ba[i] ^ bb[i];
  return diff === 0;
}

function bearerToken(request: Request): string {
  const auth = request.headers.get("authorization") ?? "";
  return auth.toLowerCase().startsWith("bearer ") ? auth.slice(7).trim() : "";
}

function sanitizeSegment(raw: string | null | undefined, fallback: string): string {
  const cleaned = (raw ?? "").replace(/[^a-zA-Z0-9._-]/g, "").slice(0, 32);
  return cleaned.length > 0 ? cleaned : fallback;
}

async function readStreamCapped(stream: ReadableStream<Uint8Array>, maxBytes: number): Promise<Uint8Array> {
  const reader = stream.getReader();
  const chunks: Uint8Array[] = [];
  let total = 0;
  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > maxBytes) {
      await reader.cancel();
      throw new Error("payload_too_large");
    }
    chunks.push(value);
  }
  const merged = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    merged.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return merged;
}

async function gunzipBytes(bytes: Uint8Array): Promise<Uint8Array> {
  const stream = new Blob([bytes]).stream().pipeThrough(new DecompressionStream("gzip"));
  return readStreamCapped(stream, MAX_DECOMPRESSED_BYTES);
}

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);

    if (request.method === "GET" && url.pathname === "/health") {
      return json({ ok: true });
    }

    if (request.method === "POST" && url.pathname === "/v1/logs") {
      if (!env.INGEST_TOKEN || !timingSafeEqual(bearerToken(request), env.INGEST_TOKEN)) {
        return json({ error: "unauthorized" }, 401);
      }

      const raw = await readStreamCapped(
        request.body ?? new ReadableStream(),
        MAX_COMPRESSED_BYTES
      ).catch(() => null);
      if (!raw || raw.byteLength === 0) {
        return json({ error: "invalid_or_oversized_body" }, 413);
      }

      const encoding = (request.headers.get("content-encoding") ?? "").toLowerCase();
      let plainBytes: Uint8Array;
      try {
        if (encoding === "gzip") {
          plainBytes = await gunzipBytes(raw);
        } else {
          if (raw.byteLength > MAX_DECOMPRESSED_BYTES) {
            return json({ error: "payload_too_large" }, 413);
          }
          plainBytes = raw;
        }
      } catch {
        return json({ error: "invalid_encoding_or_size" }, 400);
      }

      const text = new TextDecoder().decode(plainBytes);
      const rawLines = text.split(/\r?\n/).filter((l) => l.trim().length > 0);
      if (rawLines.length === 0) {
        return json({ error: "empty_batch" }, 400);
      }

      let validLines = 0;
      for (const line of rawLines) {
        try {
          const parsed = JSON.parse(line) as { schema?: number };
          if (parsed && parsed.schema === 1) validLines++;
          else return json({ error: "unsupported_schema" }, 400);
        } catch {
          return json({ error: "invalid_json_line" }, 400);
        }
      }

      const id = crypto.randomUUID();
      const now = new Date().toISOString();
      const day = now.slice(0, 10);
      const host = sanitizeSegment(request.headers.get("x-oa-host"), "unknown");
      const app = sanitizeSegment(request.headers.get("x-oa-app"), "unknown");
      const payload = rawLines.join("\n") + "\n";

      await env.LOGS_DB.prepare(
        `INSERT INTO log_batches (id, received_at, day, host, app, lines, bytes, payload_jsonl)
         VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)`
      )
        .bind(id, now, day, host, app, validLines, plainBytes.byteLength, payload)
        .run();

      return json({ ok: true, id, lines: validLines }, 202);
    }

    if (request.method === "GET" && url.pathname === "/v1/logs") {
      if (!env.ADMIN_TOKEN || !timingSafeEqual(bearerToken(request), env.ADMIN_TOKEN)) {
        return json({ error: "unauthorized" }, 401);
      }
      const day = url.searchParams.get("day");
      const host = url.searchParams.get("host");
      const limit = Math.min(Math.max(Number(url.searchParams.get("limit") ?? "50") || 50, 1), 200);

      const clauses: string[] = [];
      const bindings: unknown[] = [];
      if (day) {
        clauses.push(`day = ?${bindings.length + 1}`);
        bindings.push(day);
      }
      if (host) {
        clauses.push(`host = ?${bindings.length + 1}`);
        bindings.push(host);
      }
      const where = clauses.length > 0 ? `WHERE ${clauses.join(" AND ")}` : "";
      bindings.push(limit);

      const { results } = await env.LOGS_DB.prepare(
        `SELECT id, received_at, day, host, app, lines, bytes
         FROM log_batches ${where}
         ORDER BY received_at DESC
         LIMIT ?${bindings.length}`
      )
        .bind(...bindings)
        .all();

      return json({ batches: results });
    }

    if (request.method === "GET" && url.pathname === "/v1/logs/download") {
      if (!env.ADMIN_TOKEN || !timingSafeEqual(bearerToken(request), env.ADMIN_TOKEN)) {
        return json({ error: "unauthorized" }, 401);
      }
      const id = url.searchParams.get("id") ?? "";
      if (!id || id.length > 64) {
        return json({ error: "invalid_id" }, 400);
      }
      const row = await env.LOGS_DB.prepare(
        `SELECT payload_jsonl FROM log_batches WHERE id = ?1`
      )
        .bind(id)
        .first<{ payload_jsonl: string }>();

      if (!row) return json({ error: "not_found" }, 404);
      return new Response(row.payload_jsonl, {
        status: 200,
        headers: {
          "content-type": "application/x-ndjson; charset=utf-8",
        },
      });
    }

    return json({ error: "not_found" }, 404);
  },
};
