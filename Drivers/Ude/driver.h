#pragma once

#include <ntddk.h>
#include <wdf.h>
#include <usb.h>
#include <usbioctl.h>
#include <usbiodef.h>
#include <wdfusb.h>
#include <Udecx.h>

#include "public.h"

#define DEVICE_EMULATOR_UDE_QUEUE_DEPTH 16u
#define DEVICE_EMULATOR_UDE_OUT_ENDPOINT 0x01u
#define DEVICE_EMULATOR_UDE_IN_ENDPOINT 0x81u

typedef struct _UDE_PACKET {
    ULONG Length;
    ULONG Offset;
    UCHAR Data[DEVICE_EMULATOR_UDE_MAX_TRANSFER];
} UDE_PACKET, *PUDE_PACKET;

typedef struct _CONTROLLER_CONTEXT CONTROLLER_CONTEXT, *PCONTROLLER_CONTEXT;

typedef struct _ENDPOINT_QUEUE_CONTEXT {
    PCONTROLLER_CONTEXT Controller;
    UDECXUSBENDPOINT Endpoint;
    UCHAR EndpointAddress;
} ENDPOINT_QUEUE_CONTEXT, *PENDPOINT_QUEUE_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(ENDPOINT_QUEUE_CONTEXT, EndpointQueueGetContext);

typedef struct _ENDPOINT_CONTEXT {
    PCONTROLLER_CONTEXT Controller;
    WDFQUEUE Queue;
    UCHAR EndpointAddress;
} ENDPOINT_CONTEXT, *PENDPOINT_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(ENDPOINT_CONTEXT, EndpointGetContext);

struct _CONTROLLER_CONTEXT {
    WDFDEVICE WdfDevice;
    WDFSPINLOCK StateLock;
    UDECXUSBDEVICE UsbDevice;
    UDECXUSBENDPOINT ControlEndpoint;
    UDECXUSBENDPOINT OutEndpoint;
    UDECXUSBENDPOINT InEndpoint;
    WDFQUEUE ControlQueue;
    WDFQUEUE OutQueue;
    WDFQUEUE InQueue;
    WDFFILEOBJECT OwnerFileObject;
    WDFREQUEST PendingInRequest;
    BOOLEAN PluggedIn;

    UDE_PACKET OutPackets[DEVICE_EMULATOR_UDE_QUEUE_DEPTH];
    ULONG OutHead;
    ULONG OutTail;
    ULONG OutCount;

    UDE_PACKET ResponsePackets[DEVICE_EMULATOR_UDE_QUEUE_DEPTH];
    ULONG ResponseHead;
    ULONG ResponseTail;
    ULONG ResponseCount;
};

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(CONTROLLER_CONTEXT, ControllerGetContext);

DRIVER_INITIALIZE DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD ControllerEvtDeviceAdd;
EVT_WDF_FILE_CLEANUP ControllerEvtFileCleanup;
EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL ControllerEvtIoDeviceControl;
EVT_WDF_IO_QUEUE_IO_INTERNAL_DEVICE_CONTROL EndpointEvtIoInternalDeviceControl;
EVT_WDF_IO_QUEUE_IO_CANCELED_ON_QUEUE EndpointEvtIoCanceledOnQueue;
EVT_UDECX_WDF_DEVICE_QUERY_USB_CAPABILITY ControllerEvtQueryUsbCapability;
EVT_UDECX_USB_ENDPOINT_RESET EndpointEvtReset;
EVT_UDECX_USB_ENDPOINT_PURGE EndpointEvtPurge;
EVT_UDECX_USB_ENDPOINT_START EndpointEvtStart;
