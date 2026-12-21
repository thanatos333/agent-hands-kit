# Agent Hands Kit — MCP wrapper (dependency-free Python stdio server).
# For MCP directory builds (e.g. Glama): the server starts with no secrets
# and answers introspection (initialize / tools/list / resources/list /
# prompts/list) statically. Actual tool calls talk to the resident
# desktop-agent on the user's own machine, which is not part of this image.
FROM python:3.12-slim
WORKDIR /app
COPY desktop-agent-macos/mcp/ahk_mcp.py ./ahk_mcp.py
ENV PYTHONUNBUFFERED=1
CMD ["python3", "ahk_mcp.py"]
