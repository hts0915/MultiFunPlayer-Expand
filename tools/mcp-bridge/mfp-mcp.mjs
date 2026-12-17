#!/usr/bin/env node
/**
 * MultiFunPlayer AI Control — 零依赖 stdio ↔ Streamable HTTP MCP 桥接脚本。
 *
 * 用途：给只支持 stdio 的 MCP 宿主（如 Claude Desktop、Deepseek Harness stdio 配置等）
 *      转发 JSON-RPC 2.0 消息到 MultiFunPlayer 内置的 http://127.0.0.1:12346/mcp。
 *
 * 要求：Node.js >= 18（无需 npm install）。
 * 可选环境变量：MFP_AI_URL=http://127.0.0.1:12346/mcp
 */

import readline from 'node:readline';

const targetUrl = process.env.MFP_AI_URL || 'http://127.0.0.1:12346/mcp';

const rl = readline.createInterface({
  input: process.stdin,
  crlfDelay: Infinity,
});

function writeLine(obj) {
  process.stdout.write(`${JSON.stringify(obj)}\n`);
}

async function forwardLine(line) {
  const trimmed = line.trim();
  if (!trimmed) return;

  let parsed = null;
  try {
    parsed = JSON.parse(trimmed);
  } catch (err) {
    writeLine({
      jsonrpc: '2.0',
      id: null,
      error: { code: -32700, message: `无效 JSON：${err.message}` },
    });
    return;
  }

  try {
    const res = await fetch(targetUrl, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json',
      },
      body: trimmed,
    });

    // 202 Accepted = 通知类消息，无需向 stdout 写回
    if (res.status === 202 || res.status === 204) return;

    const text = await res.text();
    if (!text.trim()) return;

    process.stdout.write(`${text.trim()}\n`);
  } catch (err) {
    const id = parsed && !Array.isArray(parsed) && parsed.id !== undefined ? parsed.id : null;
    if (id === null && parsed && typeof parsed.method === 'string' && parsed.method.startsWith('notifications/')) {
      return;
    }

    writeLine({
      jsonrpc: '2.0',
      id,
      error: {
        code: -32000,
        message: `无法连接 MultiFunPlayer AI 控制服务（${targetUrl}）：${err.message}。请确认 MultiFunPlayer 已运行并勾选「AI 控制服务」。`,
      },
    });
  }
}

// 串行处理请求，保持与 stdin 顺序一致
let chain = Promise.resolve();
rl.on('line', (line) => {
  chain = chain.then(() => forwardLine(line));
});
