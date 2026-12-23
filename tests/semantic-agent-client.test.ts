import { spawn, type ChildProcessByStdio, type SpawnOptions } from "node:child_process";
import { fileURLToPath } from "node:url";
import type { Readable, Writable } from "node:stream";

import { describe, expect, it, vi } from "vitest";

import {
  SemanticAgentClient,
  type SemanticCommand,
} from "../src/semantic-agent-client.js";

type SemanticChild = ChildProcessByStdio<Writable, Readable, null>;
type SpawnProcess = (
  command: string,
  args: readonly string[],
  options: SpawnOptions & { stdio: ["pipe", "pipe", "ignore"] },
) => SemanticChild;

const helper = fileURLToPath(
  new URL("./helpers/fake-semantic-agent.mjs", import.meta.url),
);
const snapshot: readonly SemanticCommand[] = [{ type: "snapshot" }];

function fakeRelay(...modes: string[]): {
  spawnProcess: SpawnProcess;
  spawned: ReturnType<typeof vi.fn>;
} {
  const spawned = vi.fn();
  const spawnProcess: SpawnProcess = () => {
    const mode = modes[spawned.mock.calls.length] ?? modes.at(-1) ?? "ok";
    spawned(mode);
    return spawn(process.execPath, [helper, mode], {
      shell: false,
      stdio: ["pipe", "pipe", "ignore"],
    });
  };

  return { spawnProcess, spawned };
}

async function settleWithin<T>(promise: Promise<T>, timeoutMs = 1_000): Promise<T> {
  let timer: NodeJS.Timeout | undefined;
  const deadline = new Promise<never>((_, reject) => {
    timer = setTimeout(
      () => reject(new Error(`Promise did not settle within ${timeoutMs}ms`)),
      timeoutMs,
    );
  });

  try {
    return await Promise.race([promise, deadline]);
  } finally {
    if (timer) clearTimeout(timer);
  }
}

describe("SemanticAgentClient lifecycle", () => {
  it("rejects malformed correlated error details, invalidates the child, and reconnects queued work", async () => {
    const relay = fakeRelay("malformed-details", "ok");
    const client = new SemanticAgentClient("test-vm", "guest-agent", relay.spawnProcess);

    const active = client.execute(snapshot);
    const queued = client.execute(snapshot);

    try {
      const outcomes = await settleWithin(
        Promise.allSettled([active, queued]),
      );

      expect(outcomes[0]).toMatchObject({
        status: "rejected",
        reason: {
          code: "UPSTREAM_ERROR",
          message: "Semantic agent returned malformed error details",
        },
      });
      expect(outcomes[1]).toEqual({
        status: "fulfilled",
        value: [{ connected: true }],
      });
      expect(relay.spawned).toHaveBeenCalledTimes(2);
    } finally {
      await client.close();
    }
  });

  it("passes integer processId and windowHandle on ambiguous candidates through without invalidating the child", async () => {
    const relay = fakeRelay("ambiguous-with-window");
    const client = new SemanticAgentClient("test-vm", "guest-agent", relay.spawnProcess);

    try {
      const outcomes = await settleWithin(
        Promise.allSettled([client.execute(snapshot), client.execute(snapshot)]),
      );

      for (const outcome of outcomes) {
        expect(outcome).toMatchObject({
          status: "rejected",
          reason: {
            code: "AMBIGUOUS_MATCH",
            commandIndex: 0,
            details: {
              candidates: [
                { reference: "ref-1", role: "Button", name: "Stop", processId: 4120, windowHandle: 262658 },
                { reference: "ref-2", role: "Button", name: "Stop", processId: 5230, windowHandle: 393730 },
              ],
            },
          },
        });
      }
      expect(relay.spawned).toHaveBeenCalledTimes(1);
    } finally {
      await client.close();
    }
  });

  it("treats a non-integer candidate windowHandle as malformed error details", async () => {
    const relay = fakeRelay("ambiguous-bad-handle", "ok");
    const client = new SemanticAgentClient("test-vm", "guest-agent", relay.spawnProcess);

    try {
      await expect(settleWithin(client.execute(snapshot))).rejects.toMatchObject({
        code: "UPSTREAM_ERROR",
        message: "Semantic agent returned malformed error details",
      });
    } finally {
      await client.close();
    }
  });

  // A wait whose target stopped answering is a TIMEOUT that says why, not an ASSERTION_TIMEOUT.
  it.each([
    { reason: "wait_target_unresponsive", lastObserved: "Connecting" },
    { reason: "wait_target_unresponsive" },
    { reason: "input_target_unresponsive", charactersQueued: 12 },
    { reason: "input_target_unresponsive", charactersQueued: 0 },
    { reason: "request_deadline", completed: 2, inProgress: 2, notStarted: 1 },
    { reason: "request_deadline", completed: 0, inProgress: null, notStarted: 3 },
  ])("passes TIMEOUT details %j through intact without invalidating the child", async (details) => {
    const relay = fakeRelay(`error-details:TIMEOUT:${JSON.stringify(details)}`);
    const client = new SemanticAgentClient("test-vm", "guest-agent", relay.spawnProcess);

    try {
      const error = await settleWithin(client.execute(snapshot)).catch((reason: unknown) => reason);

      expect(error).toMatchObject({ code: "TIMEOUT", commandIndex: 0 });
      expect((error as { details?: unknown }).details).toEqual(details);
      expect(relay.spawned).toHaveBeenCalledTimes(1);
    } finally {
      await client.close();
    }
  });

  // Strict validation: only known keys and types, and details only on the code that defines them.
  it.each([
    ["an unknown reason", "TIMEOUT", { reason: "something_else" }],
    ["the superseded reason without the wait prefix", "TIMEOUT", { reason: "target_unresponsive" }],
    ["an input reason without charactersQueued", "TIMEOUT", { reason: "input_target_unresponsive" }],
    ["a negative charactersQueued", "TIMEOUT", { reason: "input_target_unresponsive", charactersQueued: -1 }],
    ["a fractional charactersQueued", "TIMEOUT", { reason: "input_target_unresponsive", charactersQueued: 1.5 }],
    ["a string charactersQueued", "TIMEOUT", { reason: "input_target_unresponsive", charactersQueued: "3" }],
    ["an unsafe-integer charactersQueued", "TIMEOUT", { reason: "input_target_unresponsive", charactersQueued: 2 ** 60 }],
    ["an input reason with an extra key", "TIMEOUT", { reason: "input_target_unresponsive", charactersQueued: 1, extra: 1 }],
    ["an input reason carrying lastObserved", "TIMEOUT", { reason: "input_target_unresponsive", charactersQueued: 1, lastObserved: "x" }],
    ["a wait reason carrying charactersQueued", "TIMEOUT", { reason: "wait_target_unresponsive", charactersQueued: 1 }],
    ["input details on another code", "NOT_FOUND", { reason: "input_target_unresponsive", charactersQueued: 1 }],
    ["request details without inProgress", "TIMEOUT", { reason: "request_deadline", completed: 1, notStarted: 1 }],
    ["request details without completed", "TIMEOUT", { reason: "request_deadline", inProgress: null, notStarted: 1 }],
    ["request details without notStarted", "TIMEOUT", { reason: "request_deadline", completed: 1, inProgress: null }],
    ["a negative completed", "TIMEOUT", { reason: "request_deadline", completed: -1, inProgress: null, notStarted: 1 }],
    ["a fractional notStarted", "TIMEOUT", { reason: "request_deadline", completed: 1, inProgress: null, notStarted: 0.5 }],
    ["a negative inProgress", "TIMEOUT", { reason: "request_deadline", completed: 1, inProgress: -1, notStarted: 0 }],
    ["a string inProgress", "TIMEOUT", { reason: "request_deadline", completed: 1, inProgress: "1", notStarted: 0 }],
    ["an unsafe-integer completed", "TIMEOUT", { reason: "request_deadline", completed: 2 ** 60, inProgress: null, notStarted: 0 }],
    ["request details with an extra key", "TIMEOUT", { reason: "request_deadline", completed: 1, inProgress: null, notStarted: 0, extra: 1 }],
    ["request details carrying charactersQueued", "TIMEOUT", { reason: "request_deadline", completed: 1, inProgress: null, notStarted: 0, charactersQueued: 1 }],
    ["request details on another code", "NOT_FOUND", { reason: "request_deadline", completed: 1, inProgress: null, notStarted: 0 }],
    ["a missing reason", "TIMEOUT", { lastObserved: "Connecting" }],
    ["an extra key", "TIMEOUT", { reason: "wait_target_unresponsive", extra: 1 }],
    ["a non-string lastObserved", "TIMEOUT", { reason: "wait_target_unresponsive", lastObserved: 5 }],
    ["candidates on a TIMEOUT", "TIMEOUT", { candidates: [{ role: "Button" }] }],
    ["non-object details", "TIMEOUT", "wait_target_unresponsive"],
    ["timeout details on another code", "NOT_FOUND", { reason: "wait_target_unresponsive" }],
    ["timeout details on an assertion timeout", "ASSERTION_TIMEOUT", { reason: "wait_target_unresponsive" }],
  ])("treats %s as malformed error details", async (_label, code, details) => {
    const relay = fakeRelay(`error-details:${code}:${JSON.stringify(details)}`, "ok");
    const client = new SemanticAgentClient("test-vm", "guest-agent", relay.spawnProcess);

    try {
      await expect(settleWithin(client.execute(snapshot))).rejects.toMatchObject({
        code: "UPSTREAM_ERROR",
        message: "Semantic agent returned malformed error details",
      });
    } finally {
      await client.close();
    }
  });

  it("close rejects active and queued work without spawning again and remains closed", async () => {
    const relay = fakeRelay("hang", "ok");
    const client = new SemanticAgentClient("test-vm", "guest-agent", relay.spawnProcess);
    const active = client.execute(snapshot);
    const queued = client.execute(snapshot);

    await vi.waitFor(() => expect(relay.spawned).toHaveBeenCalledTimes(1));
    const closing = client.close();

    try {
      const outcomes = await settleWithin(Promise.allSettled([active, queued]));
      await settleWithin(closing);

      expect(outcomes).toEqual([
        {
          status: "rejected",
          reason: expect.objectContaining({
            code: "UPSTREAM_ERROR",
            message: "Semantic agent connection closed",
          }),
        },
        {
          status: "rejected",
          reason: expect.objectContaining({
            code: "UPSTREAM_ERROR",
            message: "Semantic agent connection closed",
          }),
        },
      ]);
      expect(relay.spawned).toHaveBeenCalledTimes(1);

      await expect(client.execute(snapshot)).rejects.toMatchObject({
        code: "UPSTREAM_ERROR",
        message: "Semantic agent connection closed",
      });
      expect(relay.spawned).toHaveBeenCalledTimes(1);
    } finally {
      await client.close();
    }
  });
});
