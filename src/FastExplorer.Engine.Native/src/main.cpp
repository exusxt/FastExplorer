// FastExplorer copy engine — entry point.
// MIT License. Copyright (c) FastExplorer contributors.
//
// The engine is a long-lived child process of the FastExplorer UI. It owns no
// window and no UI thread: the client hands it two pipes (--in, --out) and
// speaks the line protocol documented in server.cpp. Keeping the copy work in a
// separate process isolates crashes, lets the engine run at a different
// integrity level later, and keeps the UI thread free.

#include "server.h"

#include <shellapi.h>

int wmain(int argc, wchar_t** argv)
{
    if (!fe::Attach(argc, argv))
    {
        // Without pipes there is nothing to do; report and leave.
        ::OutputDebugStringW(L"[FastExplorer.Engine] missing --in/--out pipe handles\n");
        return 2;
    }

    // The UI is the only client; do not let a second instance attach to the
    // same pipes by accident.
    ::SetThreadDescription(::GetCurrentThread(), L"FastExplorer engine control");

    return fe::Run();
}
