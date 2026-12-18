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
