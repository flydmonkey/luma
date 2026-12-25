#pragma once

#include "obs_session.h"

#include <obs.h>

struct CaptureLayout
{
    bool monitorFound = false;
    std::string monitorId;
    int monitorW = 0;
    int monitorH = 0;
    int canvasW = 0;
    int canvasH = 0;
    int encW = 0;
    int encH = 0;
};

CaptureLayout ResolveCaptureLayout(const StartRequest& request);
void ProbeInputs(const StartRequest& request, const CaptureLayout& layout, SessionStatus& result);
std::string ResolveCameraDeviceId(const std::string& requestedId, const std::string& requestedName);
obs_source_t* CreateInput(const char* unversionedId, const char* name, obs_data_t* settings);
