#include <cstdint>
#include <cstring>
static int selected=0,other=0;
extern "C" __declspec(dllexport) __declspec(noinline) bool MockSend(void*,int opcode,uint8_t* data,uint32_t size) {
    selected=other=0;
    if(opcode==2) for(uint32_t i=0;i+9<=size;++i) if(data[i]==17) {
        uint64_t id=0; std::memcpy(&id,data+i+1,8);
        if(id==601220) ++selected;
        if(id==440) ++other;
    }
    return true;
}
extern "C" __declspec(dllexport) __declspec(noinline) void* MockReceive(void* self,void* packet) {
    volatile auto value=reinterpret_cast<uintptr_t>(self);
    return reinterpret_cast<void*>(reinterpret_cast<uintptr_t>(packet)+value);
}
extern "C" __declspec(dllexport) int SelectedCount() { return selected; }
extern "C" __declspec(dllexport) int OtherCount() { return other; }
