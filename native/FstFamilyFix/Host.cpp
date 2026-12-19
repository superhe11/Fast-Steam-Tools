// Isolated integration host. Never connects to Steam or its services.
#include "Filter.h"
#include <windows.h>
#include <filesystem>
#include <fstream>
#include <cstring>
#include <cwchar>
using FamilyFix::Bytes;
void Var(Bytes& b,uint64_t n) { do { auto v=uint8_t(n&127); n>>=7; b.push_back(v|(n?128:0)); } while(n); }
Bytes Cat(Bytes a,const Bytes& b) { a.insert(a.end(),b.begin(),b.end()); return a; }
Bytes V(unsigned id,uint64_t n) { Bytes b; Var(b,id*8); Var(b,n); return b; }
Bytes L(unsigned id,Bytes n) { Bytes b; Var(b,id*8+2); Var(b,n.size()); return Cat(b,n); }
Bytes Frame(unsigned msg,Bytes body={},Bytes header={}) { Bytes b(8); uint32_t m=msg|0x80000000u,h=uint32_t(header.size()); std::memcpy(b.data(),&m,4); std::memcpy(b.data()+4,&h,4); return Cat(Cat(b,header),body); }
Bytes Game(unsigned id) { Bytes b(9); b[0]=17; std::memcpy(b.data()+1,&id,4); return L(1,b); }
int wmain(int argc,wchar_t** argv) {
    auto engine=LoadLibraryW(L"steamclient64.dll"); auto bst=LoadLibraryW(L"OpenSteamTool.dll");
    if(!engine || !bst || argc<2) return 1;
    auto send=reinterpret_cast<bool(*)(void*,int,uint8_t*,uint32_t)>(GetProcAddress(engine,"MockSend"));
    auto recv=reinterpret_cast<void*(*)(void*,void*)>(GetProcAddress(engine,"MockReceive"));
    auto selectedCount=reinterpret_cast<int(*)()>(GetProcAddress(engine,"SelectedCount"));
    auto otherCount=reinterpret_cast<int(*)()>(GetProcAddress(engine,"OtherCount"));
    const bool foreignHook=argc>3 && wcscmp(argv[3],L"foreign")==0;
    const bool storageStress=argc>3 && wcscmp(argv[3],L"storage-stress")==0;
    if(foreignHook) bst=LoadLibraryW(L"OtherHook.dll");
    auto install=reinterpret_cast<void(*)(void*,void*)>(GetProcAddress(bst,"InstallMockHooks"));
    install(reinterpret_cast<void*>(send),reinterpret_cast<void*>(recv));
    unsigned offset=argc>2 ? unsigned(_wtoi(argv[2])) : 8;
    for(unsigned iteration=0;iteration<120;++iteration) {
        auto body=Cat(Game(601220),Game(440));
        // A large unknown field exercises retained-buffer exhaustion without changing either game.
        if(storageStress) body=Cat(body,L(30,Bytes(512*1024)));
        auto outgoing=Frame(742,body);
        send(nullptr,2,outgoing.data(),uint32_t(outgoing.size()));
        auto one=L(2,Cat(Cat(V(1,601220),V(2,1)),L(3,V(1,123))));
        auto two=L(2,Cat(V(1,440),V(2,1)));
        const char* method="FamilyGroupsClient.NotifyRunningApps#1";
        auto incoming=Frame(147,Cat(one,two),L(12,Bytes(method,method+std::strlen(method))));
        alignas(8) uint8_t packet[48]{}; auto pointer=incoming.data(); uint32_t size=uint32_t(incoming.size()), refs=1;
        std::memcpy(packet+offset,&pointer,8); std::memcpy(packet+offset+8,&size,4); std::memcpy(packet+offset+12,&refs,4);
        recv(nullptr,packet);
        uint32_t now=0,nowRefs=0; uint8_t* nowPointer=nullptr;
        std::memcpy(&now,packet+offset+8,4); std::memcpy(&nowPointer,packet+offset,8); std::memcpy(&nowRefs,packet+offset+12,4);
        bool clear=now<incoming.size();
        auto output=std::filesystem::path(argv[1]); auto temp=output; temp+=L".tmp";
        { std::ofstream file(temp); file<<"selected="<<selectedCount()<<"\nother="<<otherCount()<<"\ncleared="<<clear<<"\npreserved="<<(nowPointer==pointer && nowRefs==refs)<<"\n"; }
        MoveFileExW(temp.c_str(),output.c_str(),MOVEFILE_REPLACE_EXISTING);
        Sleep(500);
    }
    return 0;
}
