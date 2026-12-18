// Exercises a second independent Detours user. This is not a copy of BST.
#include <windows.h>
#include <detours.h>
#include <cstdint>
using Send=bool(*)(void*,int,uint8_t*,uint32_t);
using Receive=void*(*)(void*,void*);
Send originalSend; Receive originalReceive;
bool SendHook(void* self,int opcode,uint8_t* data,uint32_t size) { return originalSend(self,opcode,data,size); }
void* ReceiveHook(void* self,void* packet) { return originalReceive(self,packet); }
extern "C" __declspec(dllexport) void InstallMockHooks(void* send,void* receive) {
    originalSend=reinterpret_cast<Send>(send); originalReceive=reinterpret_cast<Receive>(receive);
    DetourTransactionBegin(); DetourUpdateThread(GetCurrentThread());
    DetourAttach(reinterpret_cast<PVOID*>(&originalSend),reinterpret_cast<PVOID>(SendHook));
    DetourAttach(reinterpret_cast<PVOID*>(&originalReceive),reinterpret_cast<PVOID>(ReceiveHook));
    DetourTransactionCommit();
}

using TestFunction = int(*)(int);
TestFunction originalTest;
int independentCalls = 0;
int IndependentHook(int x) { ++independentCalls; return originalTest(x); }
extern "C" __declspec(dllexport) LONG PrepareIndependentHook(void* target) {
    originalTest = reinterpret_cast<TestFunction>(target);
    independentCalls = 0;
    LONG result = DetourTransactionBegin();
    if (result == NO_ERROR) result = DetourAttach(reinterpret_cast<PVOID*>(&originalTest),reinterpret_cast<PVOID>(IndependentHook));
    if (result != NO_ERROR) DetourTransactionAbort();
    return result;
}
extern "C" __declspec(dllexport) LONG CommitIndependentHook() { return DetourTransactionCommit(); }
extern "C" __declspec(dllexport) LONG RemoveIndependentHook() {
    LONG result = DetourTransactionBegin();
    if (result == NO_ERROR) result = DetourDetach(reinterpret_cast<PVOID*>(&originalTest),reinterpret_cast<PVOID>(IndependentHook));
    if (result != NO_ERROR) { DetourTransactionAbort(); return result; }
    return DetourTransactionCommit();
}
extern "C" __declspec(dllexport) int IndependentCalls() { return independentCalls; }
