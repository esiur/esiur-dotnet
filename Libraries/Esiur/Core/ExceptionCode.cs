using System;
using System.Collections.Generic;
using System.Text;

namespace Esiur.Core;

public enum ExceptionCode : ushort
{
    RuntimeException,
    HostNotReachable,
    AccessDenied,
    UserOrTokenNotFound,
    ChallengeFailed,
    ResourceNotFound,
    AttachDenied,
    InvalidMethod,
    InvokeDenied,
    CreateDenied,
    AddParentDenied,
    AddChildDenied,
    ViewAttributeDenied,
    UpdateAttributeDenied,
    StoreNotFound,
    ParentNotFound,
    ChildNotFound,
    ResourceIsNotStore,
    DeleteDenied,
    DeleteFailed,
    UpdateAttributeFailed,
    GetAttributesFailed,
    ClearAttributesFailed,
    TypeDefNotFound,
    RenameDenied,
    ClassNotFound,
    MethodNotFound,
    PropertyNotFound,
    SetPropertyDenied,
    ReadOnlyProperty,
    GeneralFailure,
    AddToStoreFailed,
    NotAttached,
    AlreadyListened,
    AlreadyUnsubscribed,
    NotSubscribable,
    ParseError,
    Timeout,
    NotSupported,
    NotImplemented,
    NotAllowed,
    RateLimitExceeded,
    ParserLimitExceeded,
    AttachmentLimitExceeded,
    AlreadyAttached,
    ConnectionLimitExceeded,
    CursorExpired,
    RevisionConflict,
    /// <summary>A lease read named an id that is not live on the connection (docs/tensor-arguments.md).</summary>
    LeaseNotFound,
    /// <summary>A leased value could not be read: a read failed, the lease ended, a wrong age, an unknown id.</summary>
    TransferFailed,
    /// <summary>The deadline of a call passed before its reply (docs/call-deadline.md).</summary>
    DeadlineExceeded,
    /// <summary>The caller cancelled the call with <c>TerminateExecution</c> (docs/call-deadline.md, "Cancel").</summary>
    Cancelled,
    /// <summary>The node is too busy to take the call; try again, or elsewhere (docs/serving.md).</summary>
    Busy
}
