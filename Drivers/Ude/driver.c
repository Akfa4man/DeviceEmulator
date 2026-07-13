#include <initguid.h>
#include "driver.h"

static NTSTATUS ControllerCreateVirtualUsbDevice(
    _In_ WDFDEVICE WdfDevice,
    _In_ USHORT VendorId,
    _In_ USHORT ProductId);

static NTSTATUS ControllerCreateEndpoint(
    _In_ PCONTROLLER_CONTEXT Controller,
    _In_ UCHAR EndpointAddress,
    _Out_ UDECXUSBENDPOINT* Endpoint,
    _Out_ WDFQUEUE* Queue);

static VOID ControllerDeleteVirtualUsbDevice(_In_ PCONTROLLER_CONTEXT Controller);
static VOID ControllerClearTransferState(_In_ PCONTROLLER_CONTEXT Controller);
static VOID EndpointCompleteInRequest(
    _In_ PCONTROLLER_CONTEXT Controller,
    _In_ WDFREQUEST Request);

static const UCHAR g_ConfigurationDescriptor[] = {
    0x09, USB_CONFIGURATION_DESCRIPTOR_TYPE,
    0x20, 0x00,
    0x01,
    0x01,
    0x00,
    0x80,
    0x32,

    0x09, USB_INTERFACE_DESCRIPTOR_TYPE,
    0x00,
    0x00,
    0x02,
    0xFF,
    0x00,
    0x00,
    0x00,

    0x07, USB_ENDPOINT_DESCRIPTOR_TYPE,
    DEVICE_EMULATOR_UDE_OUT_ENDPOINT,
    USB_ENDPOINT_TYPE_BULK,
    0x40, 0x00,
    0x00,

    0x07, USB_ENDPOINT_DESCRIPTOR_TYPE,
    DEVICE_EMULATOR_UDE_IN_ENDPOINT,
    USB_ENDPOINT_TYPE_BULK,
    0x40, 0x00,
    0x00
};

NTSTATUS
DriverEntry(
    _In_ PDRIVER_OBJECT DriverObject,
    _In_ PUNICODE_STRING RegistryPath)
{
    WDF_DRIVER_CONFIG config;

    WDF_DRIVER_CONFIG_INIT(&config, ControllerEvtDeviceAdd);
    return WdfDriverCreate(
        DriverObject,
        RegistryPath,
        WDF_NO_OBJECT_ATTRIBUTES,
        &config,
        WDF_NO_HANDLE);
}

NTSTATUS
ControllerEvtDeviceAdd(
    _In_ WDFDRIVER Driver,
    _Inout_ PWDFDEVICE_INIT DeviceInit)
{
    NTSTATUS status;
    WDFDEVICE device;
    WDF_OBJECT_ATTRIBUTES deviceAttributes;
    WDF_OBJECT_ATTRIBUTES lockAttributes;
    WDF_FILEOBJECT_CONFIG fileConfig;
    WDF_IO_QUEUE_CONFIG queueConfig;
    UDECX_WDF_DEVICE_CONFIG udecxConfig;
    PCONTROLLER_CONTEXT controller;
    DECLARE_CONST_UNICODE_STRING(deviceName, L"\\Device\\DeviceEmulatorUde");
    DECLARE_CONST_UNICODE_STRING(symbolicLink, L"\\DosDevices\\DeviceEmulatorUde");
    DECLARE_CONST_UNICODE_STRING(securityDescriptor, L"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;WD)");

    UNREFERENCED_PARAMETER(Driver);

    status = UdecxInitializeWdfDeviceInit(DeviceInit);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    WdfDeviceInitSetDeviceType(DeviceInit, FILE_DEVICE_UNKNOWN);
    WdfDeviceInitSetCharacteristics(DeviceInit, FILE_DEVICE_SECURE_OPEN, FALSE);
    WdfDeviceInitSetIoType(DeviceInit, WdfDeviceIoBuffered);

    status = WdfDeviceInitAssignName(DeviceInit, &deviceName);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    status = WdfDeviceInitAssignSDDLString(DeviceInit, &securityDescriptor);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    WDF_FILEOBJECT_CONFIG_INIT(
        &fileConfig,
        WDF_NO_EVENT_CALLBACK,
        WDF_NO_EVENT_CALLBACK,
        ControllerEvtFileCleanup);
    WdfDeviceInitSetFileObjectConfig(
        DeviceInit,
        &fileConfig,
        WDF_NO_OBJECT_ATTRIBUTES);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&deviceAttributes, CONTROLLER_CONTEXT);
    deviceAttributes.ExecutionLevel = WdfExecutionLevelPassive;

    status = WdfDeviceCreate(&DeviceInit, &deviceAttributes, &device);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    status = WdfDeviceCreateSymbolicLink(device, &symbolicLink);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    status = WdfDeviceCreateDeviceInterface(
        device,
        &GUID_DEVINTERFACE_USB_HOST_CONTROLLER,
        NULL);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    UDECX_WDF_DEVICE_CONFIG_INIT(&udecxConfig, ControllerEvtQueryUsbCapability);
    status = UdecxWdfDeviceAddUsbDeviceEmulation(device, &udecxConfig);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    controller = ControllerGetContext(device);
    RtlZeroMemory(controller, sizeof(*controller));
    controller->WdfDevice = device;

    WDF_OBJECT_ATTRIBUTES_INIT(&lockAttributes);
    lockAttributes.ParentObject = device;
    status = WdfSpinLockCreate(&lockAttributes, &controller->StateLock);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queueConfig, WdfIoQueueDispatchSequential);
    queueConfig.EvtIoDeviceControl = ControllerEvtIoDeviceControl;
    queueConfig.PowerManaged = WdfFalse;

    return WdfIoQueueCreate(
        device,
        &queueConfig,
        WDF_NO_OBJECT_ATTRIBUTES,
        WDF_NO_HANDLE);
}

VOID
ControllerEvtFileCleanup(
    _In_ WDFFILEOBJECT FileObject)
{
    WDFDEVICE device;
    PCONTROLLER_CONTEXT controller;

    device = WdfFileObjectGetDevice(FileObject);
    controller = ControllerGetContext(device);

    if (controller->OwnerFileObject == FileObject) {
        controller->OwnerFileObject = NULL;
        if (controller->UsbDevice != NULL) {
            ControllerDeleteVirtualUsbDevice(controller);
        }
    }
}

NTSTATUS
ControllerEvtQueryUsbCapability(
    _In_ WDFDEVICE UdecxWdfDevice,
    _In_ PGUID CapabilityType,
    _In_ ULONG OutputBufferLength,
    _Out_writes_bytes_to_opt_(OutputBufferLength, *ResultLength) PVOID OutputBuffer,
    _Out_ PULONG ResultLength)
{
    UNREFERENCED_PARAMETER(UdecxWdfDevice);
    UNREFERENCED_PARAMETER(CapabilityType);
    UNREFERENCED_PARAMETER(OutputBufferLength);
    UNREFERENCED_PARAMETER(OutputBuffer);

    *ResultLength = 0;
    return STATUS_NOT_SUPPORTED;
}

VOID
ControllerEvtIoDeviceControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _In_ size_t InputBufferLength,
    _In_ ULONG IoControlCode)
{
    WDFDEVICE device;
    PCONTROLLER_CONTEXT controller;
    NTSTATUS status;
    PVOID buffer;
    size_t bufferLength;
    ULONG completedLength;
    PDEVICE_EMULATOR_UDE_PLUGIN_REQUEST plugInRequest;
    PUDE_PACKET packet;
    WDFREQUEST pendingInRequest;
    WDFFILEOBJECT fileObject;

    UNREFERENCED_PARAMETER(OutputBufferLength);

    device = WdfIoQueueGetDevice(Queue);
    controller = ControllerGetContext(device);
    fileObject = WdfRequestGetFileObject(Request);
    status = STATUS_INVALID_DEVICE_REQUEST;
    completedLength = 0;
    pendingInRequest = NULL;

    switch (IoControlCode) {
    case IOCTL_DEVICE_EMULATOR_UDE_PLUG_IN:
        status = WdfRequestRetrieveInputBuffer(
            Request,
            sizeof(DEVICE_EMULATOR_UDE_PLUGIN_REQUEST),
            (PVOID*)&plugInRequest,
            &bufferLength);
        if (!NT_SUCCESS(status)) {
            break;
        }

        if (plugInRequest->Version != DEVICE_EMULATOR_UDE_PROTOCOL_VERSION ||
            plugInRequest->VendorId == 0 ||
            plugInRequest->ProductId == 0) {
            status = STATUS_INVALID_PARAMETER;
            break;
        }

        if (controller->UsbDevice != NULL) {
            status = STATUS_DEVICE_BUSY;
            break;
        }

        status = ControllerCreateVirtualUsbDevice(
            device,
            plugInRequest->VendorId,
            plugInRequest->ProductId);
        if (NT_SUCCESS(status)) {
            controller->OwnerFileObject = fileObject;
        }
        break;

    case IOCTL_DEVICE_EMULATOR_UDE_PLUG_OUT:
        if (controller->UsbDevice == NULL) {
            status = STATUS_SUCCESS;
            break;
        }
        if (controller->OwnerFileObject != fileObject) {
            status = STATUS_ACCESS_DENIED;
            break;
        }

        controller->OwnerFileObject = NULL;
        ControllerDeleteVirtualUsbDevice(controller);
        status = STATUS_SUCCESS;
        break;

    case IOCTL_DEVICE_EMULATOR_UDE_READ_REQUEST:
        if (controller->OwnerFileObject != fileObject) {
            status = STATUS_ACCESS_DENIED;
            break;
        }

        status = WdfRequestRetrieveOutputBuffer(
            Request,
            1,
            &buffer,
            &bufferLength);
        if (!NT_SUCCESS(status)) {
            break;
        }

        WdfSpinLockAcquire(controller->StateLock);
        if (controller->OutCount == 0) {
            WdfSpinLockRelease(controller->StateLock);
            status = STATUS_NO_MORE_ENTRIES;
            break;
        }

        packet = &controller->OutPackets[controller->OutTail];
        if (bufferLength < packet->Length) {
            WdfSpinLockRelease(controller->StateLock);
            status = STATUS_BUFFER_TOO_SMALL;
            break;
        }

        if (packet->Length != 0) {
            RtlCopyMemory(buffer, packet->Data, packet->Length);
        }
        completedLength = packet->Length;
        controller->OutTail = (controller->OutTail + 1) % DEVICE_EMULATOR_UDE_QUEUE_DEPTH;
        controller->OutCount--;
        WdfSpinLockRelease(controller->StateLock);
        status = STATUS_SUCCESS;
        break;

    case IOCTL_DEVICE_EMULATOR_UDE_WRITE_RESPONSE:
        if (controller->OwnerFileObject != fileObject) {
            status = STATUS_ACCESS_DENIED;
            break;
        }

        if (InputBufferLength > DEVICE_EMULATOR_UDE_MAX_TRANSFER) {
            status = STATUS_INVALID_BUFFER_SIZE;
            break;
        }

        buffer = NULL;
        bufferLength = 0;
        if (InputBufferLength != 0) {
            status = WdfRequestRetrieveInputBuffer(
                Request,
                InputBufferLength,
                &buffer,
                &bufferLength);
            if (!NT_SUCCESS(status)) {
                break;
            }
        }

        WdfSpinLockAcquire(controller->StateLock);
        if (controller->UsbDevice == NULL || !controller->PluggedIn) {
            WdfSpinLockRelease(controller->StateLock);
            status = STATUS_DEVICE_NOT_CONNECTED;
            break;
        }

        if (controller->ResponseCount == DEVICE_EMULATOR_UDE_QUEUE_DEPTH) {
            WdfSpinLockRelease(controller->StateLock);
            status = STATUS_DEVICE_BUSY;
            break;
        }

        packet = &controller->ResponsePackets[controller->ResponseHead];
        packet->Length = (ULONG)InputBufferLength;
        packet->Offset = 0;
        if (InputBufferLength != 0) {
            RtlCopyMemory(packet->Data, buffer, InputBufferLength);
        }
        controller->ResponseHead =
            (controller->ResponseHead + 1) % DEVICE_EMULATOR_UDE_QUEUE_DEPTH;
        controller->ResponseCount++;

        pendingInRequest = controller->PendingInRequest;
        controller->PendingInRequest = NULL;
        WdfSpinLockRelease(controller->StateLock);

        if (pendingInRequest != NULL) {
            EndpointCompleteInRequest(controller, pendingInRequest);
        }

        status = STATUS_SUCCESS;
        break;

    default:
        if (UdecxWdfDeviceTryHandleUserIoctl(device, Request)) {
            return;
        }
        break;
    }

    WdfRequestCompleteWithInformation(Request, status, completedLength);
}

static NTSTATUS
ControllerCreateVirtualUsbDevice(
    _In_ WDFDEVICE WdfDevice,
    _In_ USHORT VendorId,
    _In_ USHORT ProductId)
{
    PCONTROLLER_CONTEXT controller;
    PUDECXUSBDEVICE_INIT deviceInit;
    UDECX_USB_DEVICE_STATE_CHANGE_CALLBACKS deviceCallbacks;
    UDECX_USB_DEVICE_PLUG_IN_OPTIONS plugInOptions;
    UCHAR deviceDescriptor[18];
    NTSTATUS status;
    BOOLEAN deviceCreated;

    controller = ControllerGetContext(WdfDevice);
    deviceInit = NULL;
    deviceCreated = FALSE;

    RtlZeroMemory(deviceDescriptor, sizeof(deviceDescriptor));
    deviceDescriptor[0] = (UCHAR)sizeof(deviceDescriptor);
    deviceDescriptor[1] = USB_DEVICE_DESCRIPTOR_TYPE;
    deviceDescriptor[2] = 0x00;
    deviceDescriptor[3] = 0x02;
    deviceDescriptor[7] = 0x40;
    deviceDescriptor[8] = (UCHAR)(VendorId & 0xFF);
    deviceDescriptor[9] = (UCHAR)(VendorId >> 8);
    deviceDescriptor[10] = (UCHAR)(ProductId & 0xFF);
    deviceDescriptor[11] = (UCHAR)(ProductId >> 8);
    deviceDescriptor[12] = 0x00;
    deviceDescriptor[13] = 0x01;
    deviceDescriptor[17] = 0x01;

    deviceInit = UdecxUsbDeviceInitAllocate(WdfDevice);
    if (deviceInit == NULL) {
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    UDECX_USB_DEVICE_CALLBACKS_INIT(&deviceCallbacks);
    UdecxUsbDeviceInitSetStateChangeCallbacks(deviceInit, &deviceCallbacks);
    UdecxUsbDeviceInitSetSpeed(deviceInit, UdecxUsbFullSpeed);
    UdecxUsbDeviceInitSetEndpointsType(deviceInit, UdecxEndpointTypeSimple);

    status = UdecxUsbDeviceInitAddDescriptor(
        deviceInit,
        deviceDescriptor,
        (USHORT)sizeof(deviceDescriptor));
    if (!NT_SUCCESS(status)) {
        goto Exit;
    }
    status = UdecxUsbDeviceInitAddDescriptorWithIndex(
        deviceInit,
        (PUCHAR)g_ConfigurationDescriptor,
        (USHORT)sizeof(g_ConfigurationDescriptor),
        0);
    if (!NT_SUCCESS(status)) {
        goto Exit;
    }

    status = UdecxUsbDeviceCreate(
        &deviceInit,
        WDF_NO_OBJECT_ATTRIBUTES,
        &controller->UsbDevice);
    if (!NT_SUCCESS(status)) {
        goto Exit;
    }
    deviceCreated = TRUE;

    status = ControllerCreateEndpoint(
        controller,
        0,
        &controller->ControlEndpoint,
        &controller->ControlQueue);
    if (!NT_SUCCESS(status)) {
        goto Exit;
    }

    status = ControllerCreateEndpoint(
        controller,
        DEVICE_EMULATOR_UDE_OUT_ENDPOINT,
        &controller->OutEndpoint,
        &controller->OutQueue);
    if (!NT_SUCCESS(status)) {
        goto Exit;
    }

    status = ControllerCreateEndpoint(
        controller,
        DEVICE_EMULATOR_UDE_IN_ENDPOINT,
        &controller->InEndpoint,
        &controller->InQueue);
    if (!NT_SUCCESS(status)) {
        goto Exit;
    }

    ControllerClearTransferState(controller);
    UDECX_USB_DEVICE_PLUG_IN_OPTIONS_INIT(&plugInOptions);
    plugInOptions.Usb20PortNumber = 1;
    status = UdecxUsbDevicePlugIn(controller->UsbDevice, &plugInOptions);
    if (NT_SUCCESS(status)) {
        controller->PluggedIn = TRUE;
    }

Exit:
    if (!deviceCreated && deviceInit != NULL) {
        UdecxUsbDeviceInitFree(deviceInit);
    }

    if (!NT_SUCCESS(status) && controller->UsbDevice != NULL) {
        WdfObjectDelete((WDFOBJECT)controller->UsbDevice);
        controller->UsbDevice = NULL;
        controller->ControlEndpoint = NULL;
        controller->OutEndpoint = NULL;
        controller->InEndpoint = NULL;
    }

    if (!NT_SUCCESS(status)) {
        if (controller->ControlQueue != NULL) {
            WdfObjectDelete(controller->ControlQueue);
            controller->ControlQueue = NULL;
        }
        if (controller->OutQueue != NULL) {
            WdfObjectDelete(controller->OutQueue);
            controller->OutQueue = NULL;
        }
        if (controller->InQueue != NULL) {
            WdfObjectDelete(controller->InQueue);
            controller->InQueue = NULL;
        }
    }

    return status;
}

static NTSTATUS
ControllerCreateEndpoint(
    _In_ PCONTROLLER_CONTEXT Controller,
    _In_ UCHAR EndpointAddress,
    _Out_ UDECXUSBENDPOINT* Endpoint,
    _Out_ WDFQUEUE* Queue)
{
    PUDECXUSBENDPOINT_INIT endpointInit;
    UDECX_USB_ENDPOINT_CALLBACKS callbacks;
    WDF_IO_QUEUE_CONFIG queueConfig;
    WDF_OBJECT_ATTRIBUTES queueAttributes;
    WDF_OBJECT_ATTRIBUTES endpointAttributes;
    PENDPOINT_QUEUE_CONTEXT queueContext;
    PENDPOINT_CONTEXT endpointContext;
    NTSTATUS status;

    *Endpoint = NULL;
    *Queue = NULL;
    endpointInit = NULL;

    WDF_IO_QUEUE_CONFIG_INIT(&queueConfig, WdfIoQueueDispatchSequential);
    queueConfig.EvtIoInternalDeviceControl = EndpointEvtIoInternalDeviceControl;
    queueConfig.EvtIoCanceledOnQueue = EndpointEvtIoCanceledOnQueue;
    queueConfig.PowerManaged = WdfFalse;

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&queueAttributes, ENDPOINT_QUEUE_CONTEXT);
    queueAttributes.ExecutionLevel = WdfExecutionLevelPassive;
    status = WdfIoQueueCreate(
        Controller->WdfDevice,
        &queueConfig,
        &queueAttributes,
        Queue);
    if (!NT_SUCCESS(status)) {
        return status;
    }

    endpointInit = UdecxUsbSimpleEndpointInitAllocate(Controller->UsbDevice);
    if (endpointInit == NULL) {
        status = STATUS_INSUFFICIENT_RESOURCES;
        goto Exit;
    }

    UdecxUsbEndpointInitSetEndpointAddress(endpointInit, EndpointAddress);
    UDECX_USB_ENDPOINT_CALLBACKS_INIT(&callbacks, EndpointEvtReset);
    callbacks.EvtUsbEndpointPurge = EndpointEvtPurge;
    callbacks.EvtUsbEndpointStart = EndpointEvtStart;
    UdecxUsbEndpointInitSetCallbacks(endpointInit, &callbacks);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&endpointAttributes, ENDPOINT_CONTEXT);
    endpointAttributes.ExecutionLevel = WdfExecutionLevelPassive;
    status = UdecxUsbEndpointCreate(&endpointInit, &endpointAttributes, Endpoint);
    if (!NT_SUCCESS(status)) {
        goto Exit;
    }

    endpointContext = EndpointGetContext(*Endpoint);
    endpointContext->Controller = Controller;
    endpointContext->Queue = *Queue;
    endpointContext->EndpointAddress = EndpointAddress;

    queueContext = EndpointQueueGetContext(*Queue);
    queueContext->Controller = Controller;
    queueContext->Endpoint = *Endpoint;
    queueContext->EndpointAddress = EndpointAddress;

    UdecxUsbEndpointSetWdfIoQueue(*Endpoint, *Queue);

Exit:
    if (*Endpoint == NULL && endpointInit != NULL) {
        UdecxUsbEndpointInitFree(endpointInit);
    }

    if (!NT_SUCCESS(status) && *Queue != NULL) {
        WdfObjectDelete(*Queue);
        *Queue = NULL;
    }

    return status;
}

static VOID
ControllerDeleteVirtualUsbDevice(
    _In_ PCONTROLLER_CONTEXT Controller)
{
    UDECXUSBDEVICE usbDevice;

    usbDevice = Controller->UsbDevice;
    Controller->OwnerFileObject = NULL;
    Controller->PluggedIn = FALSE;
    if (usbDevice != NULL) {
        (VOID)UdecxUsbDevicePlugOutAndDelete(usbDevice);
    }

    Controller->UsbDevice = NULL;
    Controller->ControlEndpoint = NULL;
    Controller->OutEndpoint = NULL;
    Controller->InEndpoint = NULL;

    if (Controller->ControlQueue != NULL) {
        WdfObjectDelete(Controller->ControlQueue);
        Controller->ControlQueue = NULL;
    }
    if (Controller->OutQueue != NULL) {
        WdfObjectDelete(Controller->OutQueue);
        Controller->OutQueue = NULL;
    }
    if (Controller->InQueue != NULL) {
        WdfObjectDelete(Controller->InQueue);
        Controller->InQueue = NULL;
    }

    ControllerClearTransferState(Controller);
}

static VOID
ControllerClearTransferState(
    _In_ PCONTROLLER_CONTEXT Controller)
{
    WdfSpinLockAcquire(Controller->StateLock);
    Controller->PendingInRequest = NULL;
    Controller->OutHead = 0;
    Controller->OutTail = 0;
    Controller->OutCount = 0;
    Controller->ResponseHead = 0;
    Controller->ResponseTail = 0;
    Controller->ResponseCount = 0;
    WdfSpinLockRelease(Controller->StateLock);
}

VOID
EndpointEvtIoInternalDeviceControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _In_ size_t InputBufferLength,
    _In_ ULONG IoControlCode)
{
    PENDPOINT_QUEUE_CONTEXT queueContext;
    PCONTROLLER_CONTEXT controller;
    PUCHAR transferBuffer;
    ULONG transferLength;
    NTSTATUS status;
    PUDE_PACKET packet;

    UNREFERENCED_PARAMETER(OutputBufferLength);
    UNREFERENCED_PARAMETER(InputBufferLength);

    queueContext = EndpointQueueGetContext(Queue);
    controller = queueContext->Controller;
    transferBuffer = NULL;
    transferLength = 0;

    if (IoControlCode != IOCTL_INTERNAL_USB_SUBMIT_URB) {
        UdecxUrbSetBytesCompleted(Request, 0);
        UdecxUrbCompleteWithNtStatus(Request, STATUS_INVALID_DEVICE_REQUEST);
        return;
    }

    if (queueContext->EndpointAddress == DEVICE_EMULATOR_UDE_IN_ENDPOINT) {
        WdfSpinLockAcquire(controller->StateLock);
        if (controller->ResponseCount == 0) {
            controller->PendingInRequest = Request;
            WdfSpinLockRelease(controller->StateLock);
            return;
        }
        WdfSpinLockRelease(controller->StateLock);
        EndpointCompleteInRequest(controller, Request);
        return;
    }

    if (queueContext->EndpointAddress == DEVICE_EMULATOR_UDE_OUT_ENDPOINT) {
        status = UdecxUrbRetrieveBuffer(Request, &transferBuffer, &transferLength);
        if (NT_SUCCESS(status) && transferLength > DEVICE_EMULATOR_UDE_MAX_TRANSFER) {
            status = STATUS_INVALID_BUFFER_SIZE;
        }

        if (NT_SUCCESS(status)) {
            WdfSpinLockAcquire(controller->StateLock);
            if (controller->OutCount == DEVICE_EMULATOR_UDE_QUEUE_DEPTH) {
                status = STATUS_DEVICE_BUSY;
            } else {
                packet = &controller->OutPackets[controller->OutHead];
                packet->Length = transferLength;
                packet->Offset = 0;
                if (transferLength != 0) {
                    RtlCopyMemory(packet->Data, transferBuffer, transferLength);
                }
                controller->OutHead =
                    (controller->OutHead + 1) % DEVICE_EMULATOR_UDE_QUEUE_DEPTH;
                controller->OutCount++;
            }
            WdfSpinLockRelease(controller->StateLock);
        }

        UdecxUrbSetBytesCompleted(Request, NT_SUCCESS(status) ? transferLength : 0);
        UdecxUrbCompleteWithNtStatus(Request, status);
        return;
    }

    UdecxUrbSetBytesCompleted(Request, 0);
    UdecxUrbCompleteWithNtStatus(Request, STATUS_NOT_SUPPORTED);
}

static VOID
EndpointCompleteInRequest(
    _In_ PCONTROLLER_CONTEXT Controller,
    _In_ WDFREQUEST Request)
{
    PUCHAR transferBuffer;
    ULONG transferLength;
    ULONG bytesToCopy;
    ULONG available;
    PUDE_PACKET packet;
    NTSTATUS status;

    status = UdecxUrbRetrieveBuffer(Request, &transferBuffer, &transferLength);
    if (!NT_SUCCESS(status)) {
        UdecxUrbSetBytesCompleted(Request, 0);
        UdecxUrbCompleteWithNtStatus(Request, status);
        return;
    }

    bytesToCopy = 0;
    WdfSpinLockAcquire(Controller->StateLock);
    if (Controller->ResponseCount == 0) {
        WdfSpinLockRelease(Controller->StateLock);
        UdecxUrbSetBytesCompleted(Request, 0);
        UdecxUrbCompleteWithNtStatus(Request, STATUS_NO_MORE_ENTRIES);
        return;
    }

    packet = &Controller->ResponsePackets[Controller->ResponseTail];
    available = packet->Length - packet->Offset;
    bytesToCopy = min(available, transferLength);
    if (bytesToCopy != 0) {
        RtlCopyMemory(transferBuffer, packet->Data + packet->Offset, bytesToCopy);
    }
    packet->Offset += bytesToCopy;

    if (packet->Offset == packet->Length) {
        Controller->ResponseTail =
            (Controller->ResponseTail + 1) % DEVICE_EMULATOR_UDE_QUEUE_DEPTH;
        Controller->ResponseCount--;
    }
    WdfSpinLockRelease(Controller->StateLock);

    UdecxUrbSetBytesCompleted(Request, bytesToCopy);
    UdecxUrbCompleteWithNtStatus(Request, STATUS_SUCCESS);
}

VOID
EndpointEvtIoCanceledOnQueue(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request)
{
    UNREFERENCED_PARAMETER(Queue);
    UdecxUrbSetBytesCompleted(Request, 0);
    UdecxUrbCompleteWithNtStatus(Request, STATUS_CANCELLED);
}

VOID
EndpointEvtReset(
    _In_ UDECXUSBENDPOINT UdecxUsbEndpoint,
    _In_ WDFREQUEST Request)
{
    UNREFERENCED_PARAMETER(UdecxUsbEndpoint);
    WdfRequestComplete(Request, STATUS_SUCCESS);
}

VOID
EndpointEvtPurge(
    _In_ UDECXUSBENDPOINT UdecxUsbEndpoint)
{
    PENDPOINT_CONTEXT endpointContext;
    PCONTROLLER_CONTEXT controller;
    WDFREQUEST pendingRequest;

    endpointContext = EndpointGetContext(UdecxUsbEndpoint);
    controller = endpointContext->Controller;
    pendingRequest = NULL;

    if (endpointContext->EndpointAddress == DEVICE_EMULATOR_UDE_IN_ENDPOINT) {
        WdfSpinLockAcquire(controller->StateLock);
        pendingRequest = controller->PendingInRequest;
        controller->PendingInRequest = NULL;
        WdfSpinLockRelease(controller->StateLock);

        if (pendingRequest != NULL) {
            UdecxUrbSetBytesCompleted(pendingRequest, 0);
            UdecxUrbCompleteWithNtStatus(pendingRequest, STATUS_CANCELLED);
        }
    }

    UdecxUsbEndpointPurgeComplete(UdecxUsbEndpoint);
}

VOID
EndpointEvtStart(
    _In_ UDECXUSBENDPOINT UdecxUsbEndpoint)
{
    UNREFERENCED_PARAMETER(UdecxUsbEndpoint);
}
