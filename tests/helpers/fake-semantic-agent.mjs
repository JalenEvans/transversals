import { createInterface } from "node:readline";

const mode = process.argv[2];
const input = createInterface({ input: process.stdin });

input.on("line", (line) => {
  const request = JSON.parse(line);

  // "error-details:<CODE>:<json>" answers with that code and those details verbatim.
  if (mode.startsWith("error-details:")) {
    const [, code, ...rest] = mode.split(":");
    process.stdout.write(`${JSON.stringify({
      id: request.id,
      status: "error",
      error: { code, message: "failed", commandIndex: 0, details: JSON.parse(rest.join(":")) },
    })}\n`);
    return;
  }

  if (mode === "malformed-details") {
    process.stdout.write(`${JSON.stringify({
      id: request.id,
      status: "error",
      error: {
        code: "AMBIGUOUS_MATCH",
        message: "ambiguous",
        commandIndex: 0,
        details: { candidates: "not-an-array" },
      },
    })}\n`);
    return;
  }

  if (mode === "ambiguous-with-window" || mode === "ambiguous-bad-handle") {
    process.stdout.write(`${JSON.stringify({
      id: request.id,
      status: "error",
      error: {
        code: "AMBIGUOUS_MATCH",
        message: "ambiguous",
        commandIndex: 0,
        details: {
          candidates: [
            {
              reference: "ref-1",
              role: "Button",
              name: "Stop",
              processId: 4120,
              windowHandle: mode === "ambiguous-bad-handle" ? 1.5 : 262658,
            },
            { reference: "ref-2", role: "Button", name: "Stop", processId: 5230, windowHandle: 393730 },
          ],
        },
      },
    })}\n`);
    return;
  }

  if (mode === "ok") {
    process.stdout.write(`${JSON.stringify({
      id: request.id,
      status: "ok",
      results: [{ connected: true }],
    })}\n`);
  }
});
