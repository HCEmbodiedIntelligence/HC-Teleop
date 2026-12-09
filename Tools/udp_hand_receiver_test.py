#!/usr/bin/env python3
"""
HC-Teleop PICH v1 Hand Joint UDP Receiver (Port 5008) & Discovery Responder (Port 5006).

Decodes 807-byte binary hand skeleton packets:
  struct format: <4sBBIdBBfB7f26B182f
"""

import argparse
import json
import socket
import struct
import threading
import time
from typing import Any, Dict, List, Optional

PACKET_MAGIC = b"PICH"
PROTOCOL_VERSION = 1
JOINT_COUNT = 26
PACKET_FORMAT = "<4sBBIdBBfB7f26B182f"
PACKET_SIZE = struct.calcsize(PACKET_FORMAT)

DISCOVERY_REQUEST = b"PICO_DISCOVER_V1"
DISCOVERY_REPLY_PREFIX = b"PICO_RECEIVER_V1"

JOINT_NAMES = [
    "Palm",
    "Wrist",
    "ThumbMetacarpal",
    "ThumbProximal",
    "ThumbDistal",
    "ThumbTip",
    "IndexMetacarpal",
    "IndexProximal",
    "IndexIntermediate",
    "IndexDistal",
    "IndexTip",
    "MiddleMetacarpal",
    "MiddleProximal",
    "MiddleIntermediate",
    "MiddleDistal",
    "MiddleTip",
    "RingMetacarpal",
    "RingProximal",
    "RingIntermediate",
    "RingDistal",
    "RingTip",
    "LittleMetacarpal",
    "LittleProximal",
    "LittleIntermediate",
    "LittleDistal",
    "LittleTip",
]


def decode_packet(data: bytes) -> Dict[str, Any]:
    """Decode one 806-byte PICH v1 UDP packet into structured fields."""
    if len(data) != PACKET_SIZE:
        raise ValueError(f"Expected {PACKET_SIZE} bytes, got {len(data)}")

    unpacked = struct.unpack(PACKET_FORMAT, data)
    magic = unpacked[0]
    version = unpacked[1]
    hand_side = unpacked[2]
    sequence = unpacked[3]
    timestamp = unpacked[4]
    flags = unpacked[5]
    control_flags = unpacked[6]
    hand_scale = unpacked[7]
    joint_count = unpacked[8]

    if magic != PACKET_MAGIC:
        raise ValueError(f"Invalid magic {magic!r}, expected {PACKET_MAGIC!r}")
    if version != PROTOCOL_VERSION:
        raise ValueError(f"Unsupported protocol version {version}")
    if hand_side not in (0, 1):
        raise ValueError(f"Invalid hand_side {hand_side}")

    head_pose = unpacked[9:16]
    status_flags = list(unpacked[16 : 16 + JOINT_COUNT])
    flat_poses = unpacked[16 + JOINT_COUNT :]

    joints: List[Dict[str, Any]] = []
    for i in range(JOINT_COUNT):
        base = i * 7
        joints.append(
            {
                "index": i,
                "name": JOINT_NAMES[i],
                "status": status_flags[i],
                "pos": flat_poses[base : base + 3],
                "rot": flat_poses[base + 3 : base + 7],
            }
        )

    return {
        "version": version,
        "hand_side": hand_side,
        "hand_name": "Left" if hand_side == 0 else "Right",
        "sequence": sequence,
        "timestamp": timestamp,
        "flags": flags,
        "tracked": bool(flags & 0x01),
        "aim_valid": bool(flags & 0x02),
        "index_pinching": bool(flags & 0x04),
        "stop_packet": bool(flags & 0x80),
        "control_flags": control_flags,
        "arm_follow_enabled": bool(control_flags & 0x01),
        "arm_follow_pressed": bool(control_flags & 0x02),
        "arm_follow_released": bool(control_flags & 0x04),
        "both_dorsal_up": bool(control_flags & 0x08),
        "both_fist_armed": bool(control_flags & 0x10),
        "robot_home_triggered": bool(control_flags & 0x20),
        "palms_together_holding": bool(control_flags & 0x40),
        "hand_scale": hand_scale,
        "joint_count": joint_count,
        "head_pos": head_pose[0:3],
        "head_rot": head_pose[3:7],
        "joints": joints,
    }


def build_discovery_reply(pose_port: int) -> bytes:
    return f"PICO_RECEIVER_V1|{pose_port}".encode("ascii")


def discovery_responder(discovery_port: int, pose_port: int, stop_event: threading.Event) -> None:
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(("0.0.0.0", discovery_port))
    sock.settimeout(0.5)
    reply_bytes = build_discovery_reply(pose_port)
    try:
        while not stop_event.is_set():
            try:
                payload, addr = sock.recvfrom(1024)
            except socket.timeout:
                continue
            if payload.startswith(DISCOVERY_REQUEST):
                sock.sendto(reply_bytes, addr)
    finally:
        sock.close()


def format_joint(joint: Dict[str, Any]) -> str:
    p = joint["pos"]
    return f"{joint['name']}=({p[0]:+.3f},{p[1]:+.3f},{p[2]:+.3f})"


def run_receiver(listen_ip: str, port: int, discovery_port: int, pose_port: int, no_discovery: bool) -> None:
    stop_event = threading.Event()
    disc_thread: Optional[threading.Thread] = None
    if not no_discovery:
        disc_thread = threading.Thread(
            target=discovery_responder, args=(discovery_port, pose_port, stop_event), daemon=True
        )
        disc_thread.start()

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind((listen_ip, port))
    sock.settimeout(0.5)

    print(
        f"[PICH v1] Listening for 26-joint hand packets ({PACKET_SIZE} bytes) on {listen_ip}:{port}"
        + ("" if no_discovery else f" (discovery responder on :{discovery_port})")
    )

    counts = {0: 0, 1: 0}
    last_print = time.monotonic()
    latest: Dict[int, Dict[str, Any]] = {}

    try:
        while True:
            try:
                data, _ = sock.recvfrom(2048)
            except socket.timeout:
                continue

            try:
                pkt = decode_packet(data)
            except ValueError:
                continue

            side = pkt["hand_side"]
            counts[side] += 1
            latest[side] = pkt

            if pkt["arm_follow_pressed"] and side == 1:
                print(f"[FOLLOW ON] seq={pkt['sequence']} (Virtual Right Grip PRESSED)")
            if pkt["arm_follow_released"] and side == 1:
                print(f"[FOLLOW OFF] seq={pkt['sequence']} (Virtual Right Grip RELEASED)")
            if pkt["robot_home_triggered"] and side == 1:
                print(f"[ROBOT HOME] seq={pkt['sequence']} (Palms-Together Home TRIGGERED)")

            if pkt["stop_packet"]:
                print(f"[STOP] {pkt['hand_name']} seq={pkt['sequence']}")

            now = time.monotonic()
            elapsed = now - last_print
            if elapsed >= 1.0:
                l_hz = counts[0] / elapsed
                r_hz = counts[1] / elapsed
                counts[0] = 0
                counts[1] = 0
                last_print = now

                follow_state = 1 if (1 in latest and latest[1]["arm_follow_enabled"]) else 0
                parts = [f"L={l_hz:.1f}Hz R={r_hz:.1f}Hz follow={follow_state}"]
                for s in (0, 1):
                    if s in latest:
                        hp = latest[s]
                        wrist = format_joint(hp["joints"][1])
                        idx_tip = format_joint(hp["joints"][10])
                        parts.append(
                            f"{hp['hand_name']}[trk={int(hp['tracked'])} pinch={int(hp['index_pinching'])} armed={int(hp['both_fist_armed'])} scale={hp['hand_scale']:.2f} {wrist} {idx_tip}]"
                        )
                print(" | ".join(parts))
    except KeyboardInterrupt:
        print("\nReceiver stopped.")
    finally:
        stop_event.set()
        sock.close()
        if disc_thread is not None:
            disc_thread.join(timeout=1.0)


def main() -> None:
    parser = argparse.ArgumentParser(description="HC-Teleop Hand Joint UDP v1 Receiver")
    parser.add_argument("--ip", default="0.0.0.0", help="Listen IP (default: 0.0.0.0)")
    parser.add_argument("--port", type=int, default=5008, help="Hand UDP port (default: 5008)")
    parser.add_argument("--discovery-port", type=int, default=5006, help="Discovery port (default: 5006)")
    parser.add_argument("--pose-port", type=int, default=5005, help="Advertised pose port in discovery reply (default: 5005)")
    parser.add_argument("--no-discovery", action="store_true", help="Disable UDP 5006 discovery responder")
    parser.add_argument("--decode-sample", help="Decode a binary 806-byte sample file and print summary JSON")
    args = parser.parse_args()

    if args.decode_sample:
        with open(args.decode_sample, "rb") as f:
            pkt = decode_packet(f.read())
        print(json.dumps(pkt, indent=2))
        return

    run_receiver(args.ip, args.port, args.discovery_port, args.pose_port, args.no_discovery)


if __name__ == "__main__":
    main()
