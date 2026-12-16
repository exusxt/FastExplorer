// FastExplorer copy engine — control server.
// MIT License. Copyright (c) FastExplorer contributors.

#pragma once

#include "common.h"

namespace fe {

// Binds the input/output pipes given by the client command line.
bool Attach(int argc, wchar_t** argv);

// Handles one command line (UTF-8 JSON). Returns false when the engine should
// stop accepting commands.
bool HandleCommand(const std::string& line);

// Reads and dispatches commands until the client closes the pipe or a
// `shutdown` command arrives.
int Run();

// Writes every pending event to the output pipe. Returns false when the pipe
// is broken (the client went away).
bool Flush();

// Event helpers used by job threads.
void PostEvent(std::string json);

} // namespace fe
