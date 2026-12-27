// ETS2 telemetry plugin: sends RPM, hard braking, hazard and engine state to RpmLights.exe.
// Build: build-ets2.cmd. Goes in <ETS2>\bin\win_x64\plugins.
#include <winsock2.h>
#include <windows.h>
#pragma comment(lib, "ws2_32.lib")

#ifndef PORT
#define PORT 47290 // keep in sync with RpmLights.cs
#endif
static const float MaxRpm = 1700;        // the lights are full here; trucks rarely rev to their real limit
static const float HardBrake = 0.8f;     // share of brake pedal travel that counts as braking hard
static const float BrakeMinSpeed = 2.8f; // m/s, about 10 km/h

// The parts of the SCS Telemetry SDK 1.x interface used here (64-bit layout).
typedef int Result;
typedef unsigned int U32;
enum { ResultOk = 0, ResultUnsupported = -1, ResultError = -7 };
enum { TypeBool = 1, TypeFloat = 5 };
enum { EventFrameEnd = 2 };

struct Value { U32 type, padding; union { unsigned char asBool; float asFloat; double raw[5]; }; };
typedef void (*EventCallback)(U32 event, const void *info, void *context);
typedef void (*ChannelCallback)(const char *name, U32 index, const Value *value, void *context);
struct InitParams
{
    const char *gameName, *gameId;
    U32 gameVersion, padding;
    void (*log)(int type, const char *message);
    Result (*registerEvent)(U32 event, EventCallback callback, void *context);
    Result (*unregisterEvent)(U32 event);
    Result (*registerChannel)(const char *name, U32 index, U32 type, U32 flags, ChannelCallback callback, void *context);
    Result (*unregisterChannel)(const char *name, U32 index, U32 type);
};
static_assert(sizeof(Value) == 48 && sizeof(InitParams) == 64,
              "must match the SDK");

static SOCKET udp = INVALID_SOCKET;
static float rpm, brake, speed;
static bool hazards, bulbsLit, engineOn;
static ULONGLONG lastSend;

static void onFloat(const char *, U32, const Value *value, void *target)
{
    if (value) *(float *)target = value->asFloat;
}

static void onBool(const char *, U32, const Value *value, void *target)
{
    if (value) *(bool *)target = value->asBool != 0;
}

static void onFrameEnd(U32, const void *, void *)
{
    ULONGLONG now = GetTickCount64();
    if (now - lastSend < 15) return;
    lastSend = now;
    // same layout as rpmLights.lua: rpm, max rpm, abs, signals
    // ETS2 does not share ABS, so braking hard while moving forward stands in for it
    float abs = brake >= HardBrake && speed > BrakeMinSpeed ? 1.0f : 0.0f;
    float packet[4] = { rpm, MaxRpm, abs, (float)((hazards ? 3 : 0) + (bulbsLit ? 4 : 0) + (engineOn ? 8 : 0)) };
    sockaddr_in to = {};
    to.sin_family = AF_INET;
    to.sin_port = htons(PORT);
    to.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    sendto(udp, (const char *)packet, sizeof(packet), 0, (const sockaddr *)&to, sizeof(to));
}

extern "C" __declspec(dllexport) Result scs_telemetry_init(U32 version, const InitParams *game)
{
    if (version >> 16 != 1) return ResultUnsupported;

    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) return ResultError;
    udp = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    u_long nonBlocking = 1; // never hold up the game
    if (udp != INVALID_SOCKET) ioctlsocket(udp, FIONBIO, &nonBlocking);

    // the game drops all registrations itself when this fails or the plugin is unloaded
    if (udp == INVALID_SOCKET
        || game->registerEvent(EventFrameEnd, onFrameEnd, 0) != ResultOk
        || game->registerChannel("truck.engine.rpm", (U32)-1, TypeFloat, 0, onFloat, &rpm) != ResultOk)
    {
        game->log(2, "[rpm-lights] could not start");
        if (udp != INVALID_SOCKET) closesocket(udp);
        udp = INVALID_SOCKET;
        WSACleanup();
        return ResultError;
    }
    // RPM still works if a game version lacks these
    game->registerChannel("truck.effective.brake", (U32)-1, TypeFloat, 0, onFloat, &brake);
    game->registerChannel("truck.speed", (U32)-1, TypeFloat, 0, onFloat, &speed);
    game->registerChannel("truck.hazard.warning", (U32)-1, TypeBool, 0, onBool, &hazards);
    game->registerChannel("truck.light.lblinker", (U32)-1, TypeBool, 0, onBool, &bulbsLit);
    game->registerChannel("truck.engine.enabled", (U32)-1, TypeBool, 0, onBool, &engineOn);
    game->log(0, "[rpm-lights] started");
    return ResultOk;
}

extern "C" __declspec(dllexport) void scs_telemetry_shutdown()
{
    if (udp == INVALID_SOCKET) return;
    closesocket(udp);
    udp = INVALID_SOCKET;
    WSACleanup();
    rpm = brake = speed = 0;
    hazards = bulbsLit = engineOn = false;
}
