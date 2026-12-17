"""Forward encrypted IMAPS from one authorized LAN client to Docker on loopback."""
import asyncio
import ipaddress
import sys
from pathlib import Path


async def pump(reader, writer):
    while chunk := await asyncio.wait_for(reader.read(65536), timeout=1800):
        writer.write(chunk)
        await asyncio.wait_for(writer.drain(), timeout=120)


async def main(local, client, demo=False):
    port = 19993 if demo else 29993
    for address in (local, client):
        ip = ipaddress.IPv4Address(address)
        if not ip.is_private or ip.is_loopback or ip.is_unspecified:
            sys.exit("Specify private IPv4 addresses.")
    root = Path(__file__).resolve().parent
    marker = ".local/lan-ip" if demo else ".local/live/lan-ip"
    if (root / marker).read_text().strip() != local:
        sys.exit("Regenerate the corresponding certificate for this LAN address first.")
    slots = asyncio.Semaphore(12)

    async def accept(reader, writer):
        peer = writer.get_extra_info("peername")[0]
        if peer not in (client, local) or slots.locked():
            writer.close()
            return
        async with slots:
            upstream = None
            try:
                other, upstream = await asyncio.wait_for(
                    asyncio.open_connection("127.0.0.1", port), timeout=5)
                tasks = [asyncio.create_task(pump(reader, upstream)),
                         asyncio.create_task(pump(other, writer))]
                _, pending = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
                for task in pending:
                    task.cancel()
                await asyncio.gather(*tasks, return_exceptions=True)
            except (OSError, asyncio.TimeoutError):
                pass
            finally:
                writer.close()
                if upstream:
                    upstream.close()

    async with await asyncio.start_server(accept, local, port) as server:
        await server.serve_forever()


if __name__ == "__main__":
    demo = sys.argv[1:2] == ["--demo"]
    args = sys.argv[2:] if demo else sys.argv[1:]
    if len(args) != 2:
        sys.exit("Usage: python3 lan.py [--demo] MAC_IP CLIENT_IP")
    asyncio.run(main(*args, demo=demo))
