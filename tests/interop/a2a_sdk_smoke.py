"""Optional live interop check: pip install a2a-sdk==1.3.1 httpx

Start a hub with no active workers, then run:
    python tests/interop/a2a_sdk_smoke.py http://127.0.0.1:5180
Set LLM_HUDDLE_API_KEY when the hub requires bearer authentication.
"""

import argparse
import asyncio
import os
import uuid
from importlib.metadata import version

import httpx
from a2a.client import ClientConfig, create_client
from a2a.types import a2a_pb2 as pb


async def check(base_url: str) -> None:
    async with httpx.AsyncClient(timeout=15, trust_env=False) as http:
        discovery = await http.get(base_url.rstrip("/") + "/.well-known/agent-card.json")
        discovery.raise_for_status()
        key = os.environ.get("LLM_HUDDLE_API_KEY")
        if key:
            http.headers["Authorization"] = "Bearer " + key
        config = ClientConfig(streaming=False, polling=True, httpx_client=http,
                              supported_protocol_bindings=["JSONRPC"])
        async with await create_client(base_url, config) as client:
            context = str(uuid.uuid4())
            request = pb.SendMessageRequest(message=pb.Message(
                message_id=str(uuid.uuid4()), context_id=context, role=pb.ROLE_USER,
                parts=[pb.Part(text="Independent SDK integration test task")]),
                configuration=pb.SendMessageConfiguration(return_immediately=True))
            events = [event async for event in client.send_message(request)]
            assert len(events) == 1 and events[0].HasField("task")
            task = events[0].task
            assert task.id and task.context_id == context
            assert task.status.state == pb.TASK_STATE_SUBMITTED
            queried = await client.get_task(pb.GetTaskRequest(id=task.id))
            assert queried.id == task.id and queried.context_id == context
            assert queried.status.state == pb.TASK_STATE_SUBMITTED
            canceled = await client.cancel_task(pb.CancelTaskRequest(id=task.id))
            assert canceled.id == task.id and canceled.status.state == pb.TASK_STATE_CANCELED
            after = await client.get_task(pb.GetTaskRequest(id=task.id))
            assert after.status.state == pb.TASK_STATE_CANCELED
            print(f"PASS official a2a-sdk {version('a2a-sdk')}: discovery, JSONRPC send/get/cancel/get")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base_url", help="Running LLM Huddle hub base URL")
    asyncio.run(check(parser.parse_args().base_url))
