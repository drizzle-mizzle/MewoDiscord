"""Распознавание короткого отрывка PCM из стандартного ввода."""

import asyncio
import io
import json
import struct
import sys
import wave

from aiohttp_retry import ExponentialRetry
from shazamio import HTTPClient, Shazam


def wav(pcm):
    output = io.BytesIO()
    with wave.open(output, "wb") as stream:
        stream.setparams((1, 2, 16000, 0, "NONE", "NONE"))
        samples = bytearray(len(pcm) // 2)
        for i, (value,) in enumerate(struct.iter_unpack("<f", pcm)):
            struct.pack_into("<h", samples, 2 * i, int(max(-1, min(1, value)) * 32767))
        stream.writeframes(samples)
    return output.getvalue()


async def recognize(data, client):
    response = await Shazam(http_client=client).recognize(data)
    if not isinstance(response.get("matches"), list):
        raise ValueError("Invalid response")
    if not response["matches"]:
        return {}
    track = response["track"]
    return {"artist": track["subtitle"], "title": track["title"]}


async def main():
    pcm = sys.stdin.buffer.read(640001)
    if not 192000 <= len(pcm) <= 640000 or len(pcm) % 4:
        raise ValueError("Invalid sample")
    data = wav(pcm)
    if sys.argv[1:] == ["--self-test"]:
        class OfflineClient:
            async def request(self, method, url, **kwargs):
                signature = kwargs["json"]["signature"]["uri"]
                assert signature.startswith("data:audio/vnd.shazam.sig")
                return {"matches": [{}], "track": {"subtitle": "Artist", "title": "Title"}}

        assert await recognize(data, OfflineClient()) == {"artist": "Artist", "title": "Title"}
        return
    async with HTTPClient(retry_options=ExponentialRetry(attempts=1)) as client:
        result = await asyncio.wait_for(recognize(data, client), timeout=6)
    print(json.dumps(result))


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except Exception as error:
        sys.exit(type(error).__name__)
