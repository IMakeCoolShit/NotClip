using System.Runtime.InteropServices;

namespace NotClip.Platform;

// The parts of Windows UI Automation (UIAutomationClient.idl) the screen-text reader uses. COM calls go by position in
// the interface, so every method before the last one used is listed, in the SDK's order; the ones NotClip never calls
// are placeholders that only hold their place.
#pragma warning disable CA1822, IDE0051, IDE1006

[StructLayout(LayoutKind.Sequential)]
internal struct UiaPoint(int x, int y)
{
    public int X = x;
    public int Y = y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct UiaRect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

[ComImport]
[Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomation
{
    [return: MarshalAs(UnmanagedType.Bool)]
    public bool CompareElements(IUIAutomationElement first, IUIAutomationElement second);

    public void CompareRuntimeIds();

    public void GetRootElement();

    public void ElementFromHandle();

    public IUIAutomationElement? ElementFromPoint(UiaPoint point);

    public void GetFocusedElement();

    public void GetRootElementBuildCache();

    public void ElementFromHandleBuildCache();

    public void ElementFromPointBuildCache();

    public void GetFocusedElementBuildCache();

    public void CreateTreeWalker();

    public IUIAutomationTreeWalker ControlViewWalker { get; }

    public IUIAutomationTreeWalker ContentViewWalker { get; }

    public IUIAutomationTreeWalker RawViewWalker { get; }
}

[ComImport]
[Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationElement
{
    public void SetFocus();

    public void GetRuntimeId();

    public void FindFirst();

    public void FindAll();

    public void FindFirstBuildCache();

    public void FindAllBuildCache();

    public void BuildUpdatedCache();

    public void GetCurrentPropertyValue();

    public void GetCurrentPropertyValueEx();

    public void GetCachedPropertyValue();

    public void GetCachedPropertyValueEx();

    public void GetCurrentPatternAs();

    public void GetCachedPatternAs();

    [return: MarshalAs(UnmanagedType.IUnknown)]
    public object? GetCurrentPattern(int patternId);

    public void GetCachedPattern();

    public void GetCachedParent();

    public void GetCachedChildren();

    public int CurrentProcessId { get; }

    public int CurrentControlType { get; }

    public string CurrentLocalizedControlType { [return: MarshalAs(UnmanagedType.BStr)] get; }

    public string CurrentName { [return: MarshalAs(UnmanagedType.BStr)] get; }

    public void CurrentAcceleratorKey();

    public void CurrentAccessKey();

    public void CurrentHasKeyboardFocus();

    public void CurrentIsKeyboardFocusable();

    public void CurrentIsEnabled();

    public void CurrentAutomationId();

    public void CurrentClassName();

    public void CurrentHelpText();

    public void CurrentCulture();

    public void CurrentIsControlElement();

    public void CurrentIsContentElement();

    public int CurrentIsPassword { get; }

    public void CurrentNativeWindowHandle();

    public void CurrentItemType();

    public void CurrentIsOffscreen();

    public void CurrentOrientation();

    public void CurrentFrameworkId();

    public void CurrentIsRequiredForForm();

    public void CurrentItemStatus();

    public UiaRect CurrentBoundingRectangle { get; }
}

[ComImport]
[Guid("4042c624-389c-4afc-a630-9df854a541fc")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTreeWalker
{
    public IUIAutomationElement? GetParentElement(IUIAutomationElement element);
}

[ComImport]
[Guid("32eba289-3583-42c9-9c59-3b6d9a1e9b6a")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTextPattern
{
    public IUIAutomationTextRange? RangeFromPoint(UiaPoint point);

    public void RangeFromChild();

    public IUIAutomationTextRangeArray? GetSelection();

    public IUIAutomationTextRangeArray? GetVisibleRanges();

    public IUIAutomationTextRange DocumentRange { get; }
}

[ComImport]
[Guid("ce4ae76a-e717-4c98-81ea-47371d028eb6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTextRangeArray
{
    public int Length { get; }

    public IUIAutomationTextRange GetElement(int index);
}

[ComImport]
[Guid("a543cc6a-f4ae-494b-8239-c814481187a8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTextRange
{
    public IUIAutomationTextRange Clone();

    [return: MarshalAs(UnmanagedType.Bool)]
    public bool Compare(IUIAutomationTextRange range);

    public int CompareEndpoints(int sourceEndpoint, IUIAutomationTextRange range, int targetEndpoint);

    public void ExpandToEnclosingUnit(int unit);

    public void FindAttribute();

    public void FindText();

    [return: MarshalAs(UnmanagedType.Struct)]
    public object GetAttributeValue(int attributeId);

    [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_R8)]
    public double[]? GetBoundingRectangles();

    public void GetEnclosingElement();

    [return: MarshalAs(UnmanagedType.BStr)]
    public string GetText(int maxLength);

    public int Move(int unit, int count);

    public int MoveEndpointByUnit(int endpoint, int unit, int count);

    public void MoveEndpointByRange(int sourceEndpoint, IUIAutomationTextRange range, int targetEndpoint);

    public void Select();
}

#pragma warning restore CA1822, IDE0051, IDE1006
