// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace RyuJitSharp;

public partial class GenTree
{
    internal genTreeOps _oper;

    internal var_types _type;

    // Only used to save gtOper when we destroy a node, to aid debugging.
    internal genTreeOps _operSave
    {
        get
        {
            return GetDebugData()?.OperSave ?? default;
        }

        set
        {
            if (GetDebugData() is { } debugData)
            {
                debugData.OperSave = value;
            }
        }
    }

    /// <summary>0 or the CSE index (negated if def)</summary>
    /// <remarks>valid only for CSE expressions</remarks>
    internal sbyte _cseNum;

    /// <summary>Used for nodes that are in LIR. See LIR.Flags in lir.h for the various flags.</summary>
    internal LIR.Flags _lirFlags;

    private AssertionInfo _assertionInfo;

    /// <summary>estimate of expression execution cost</summary>
    private byte _costEx;

    /// <summary>estimate of expression code size cost</summary>
    private byte _costSz;

    /// <summary>This stores the register assigned to the node. If a register is not assigned, _gtRegNum is set to REG_NA.</summary>
    private regNumber _regNum;

    private GenTreeFlags _flags;

    internal GenTreeDebugFlags _debugFlags
    {
        get
        {
            return GetDebugData()?.Flags ?? default;
        }

        set
        {
            if (GetDebugData() is { } debugData)
            {
                debugData.Flags = value;
            }
        }
    }

    internal ValueNumPair _vnPair;

    private GenTree? _next;

    private GenTree? _prev;

    protected internal GenTree(genTreeOps oper, var_types type)
    {
        assert(oper.StructType == GetType());

        _oper = oper;
        _type = type;

        _regNum = REG_NA;
        _vnPair = new ValueNumPair();

        if (Configuration.COUNT_AST_OPERS)
        {
            _ = System.Threading.Interlocked.Increment(ref GetNodeCount((uint)oper));
        }

        if (Configuration.DEBUG)
        {
            _useNum = -1;
            _treeId = JitTls.GetNextCompGenTreeID();
        }
    }

    [Conditional("DEBUG")]
    private void ValidateContainment(bool result)
    {
        assert(Debugger.IsAttached || IsLirOp);

        if (!CanBeContained)
        {
            assert(!result);
        }

        if (result)
        {
            assert(!IsUnusedValue);
        }
    }

    /// <summary>Preserve an unthreaded node's metadata and logical identity when replacing its CLR representation.</summary>
    protected GenTree(genTreeOps oper, var_types type, GenTree source)
        : this(oper, type, source, NodeThreading.None)
    {
    }

    /// <remarks>Threaded owners must transfer links after construction. All-trees assertion updates retain forward traversal until remorphing rebuilds the statement. LIR owners use Range.ReplaceNode.</remarks>
    protected GenTree(genTreeOps oper, var_types type, GenTree source, NodeThreading threading)
    {
        assert(threading is NodeThreading.None or NodeThreading.AllLocals or NodeThreading.AllTrees or NodeThreading.LIR);
        assert((threading is not NodeThreading.None) || ((source._prev is null) && (source._next is null)));
        assert(oper.StructType == GetType());
        _oper = oper;
        _type = type;
        _cseNum = source._cseNum;
        _lirFlags = source._lirFlags;
        _assertionInfo = source._assertionInfo;
        _costEx = source._costEx;
        _costSz = source._costSz;
        _regNum = source._regNum;
        _flags = source._flags & GTF_NODE_MASK;
        _vnPair = source._vnPair;
        CopyDebugDataFrom(source);
    }

    public AssertionInfo AssertionInfo
    {
        get
        {
            return _assertionInfo;
        }

        set
        {
            _assertionInfo = value;
        }
    }

    /// <summary>check whether this tree node may be a subcomponent of its parent for purposes of code generation.</summary>
    public bool CanBeContained
    {
        get
        {
            if (!Configuration.DEBUG)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.ContainmentDiagnosticsAreOnlyAvailableInDebugBuilds);
            }

            assert(Debugger.IsAttached || IsLirOp);
            var result = true;

            if (IsMultiRegStoreLclVar)
            {
                result = false;
            }
            else if (HasReg(compiler: null))
            {
                result = false;
            }
            else if (!IsValue || ((_oper.DebugKind & DBK_NOCONTAIN) != 0))
            {
                // It is not possible for nodes that do not produce values or that are not containable values to be contained.
                result = false;
            }
            else if (_oper.IsHWIntrinsic)
            {
                result = IsContainableHWIntrinsic;
            }

            return result;
        }
    }

    public bool CanCse
    {
        get
        {
            return (_flags & GTF_DONT_CSE) is 0;
        }

        set
        {
            _flags = (_flags & ~GTF_DONT_CSE) | (value ? 0 : GTF_DONT_CSE);
        }
    }

    public byte CostEx
    {
        get
        {
            assert(Debugger.IsAttached || _costsInitialized);
            return _costEx;
        }
    }

    public byte CostSz
    {
        get
        {
            assert(Debugger.IsAttached || _costsInitialized);
            return _costSz;
        }
    }

    public GenTree Data
    {
        get
        {
            if (_oper.IsStore)
            {
                if (_oper is GT_STORE_LCL_VARS)
                {
                    return AsStoreLclVars().Data;
                }
                if (_oper.IsLocalStore)
                {
                    return AsLclVarCommon().Data;
                }
                else
                {
                    return AsIndir().Data;
                }
            }
            else
            {
                assert(Debugger.IsAttached);
                return null!;
            }
        }
    }

    public ref GenTree DataRef
    {
        get
        {
            if (_oper.IsStore)
            {
                if (_oper is GT_STORE_LCL_VARS)
                {
                    return ref AsStoreLclVars().DataRef;
                }
                if (_oper.IsLocalStore)
                {
                    return ref AsLclVarCommon().DataRef;
                }
                else
                {
                    return ref AsIndir().DataRef;
                }
            }
            else
            {
                assert(Debugger.IsAttached);
                return ref Unsafe.NullRef<GenTree>();
            }
        }
    }

    public GenTree EffectiveVal
    {
        get
        {
            var result = this;

            while (result._oper is GT_COMMA)
            {
                result = result.AsOp().Op2;
            }

            return result;
        }
    }

    public static ref GenTree EffectiveUse(ref GenTree use)
    {
        while (use.Oper is GT_COMMA)
        {
            use = ref use.AsOp().Op2Ref;
        }

        return ref use;
    }

    public GenTree CommaStoreVal
    {
        get
        {
            if (_oper is GT_COMMA)
            {
                var comma = AsOp();
                if ((comma.Op2.Oper is GT_LCL_VAR) && (comma.Op1.Oper is GT_STORE_LCL_VAR) &&
                    (comma.Op1.AsLclVarCommon().LclNum == comma.Op2.AsLclVarCommon().LclNum))
                {
                    return comma.Op1.AsLclVarCommon().Data;
                }
            }

            return this;
        }
    }

    public bool GeneratesAssertion => _assertionInfo.HasAssertion;

    /// <summary>Determine whether this node is a last use of any value</summary>
    /// <remarks>This must be a GenTreeLclVar or GenTreeCopyOrReload node.</remarks>
    public bool HasLastUse
    {
        get
        {
            if (_oper is GT_STORE_LCL_VARS)
            {
                return AsStoreLclVars().HasAnyDestinationLastUse;
            }
            assert(Debugger.IsAttached || _oper.IsAnyLocal || _oper.IsCopyOrReload);
            return (_flags & (GTF_VAR_DEATH_MASK)) is not 0;
        }
    }

    public bool HasOrderingSideEffect
    {
        get
        {
            assert(Debugger.IsAttached || SupportsOrderingSideEffect());
            return (_flags & GTF_ORDER_SIDEEFF) != 0;
        }

        set
        {
            assert(SupportsOrderingSideEffect());
            _flags |= GTF_ORDER_SIDEEFF;
        }
    }

    public bool HasOverflowCheck
    {
        get
        {
            assert(Debugger.IsAttached || _oper.MayOverflow);
            return (_flags & GTF_OVERFLOW) is not 0;
        }
    }

    public bool HasOverflowCheckEx => _oper.MayOverflow && HasOverflowCheck;

    public GenTree IndirOrArrMetaDataAddr
    {
        get
        {
            if (_oper.IsIndir)
            {
                // Atomic operators use GenTreeOp, but share the address operand with GenTreeIndir.
                var addr = ((GenTreeOp)this).Op1;
                assert(varTypeIsI(addr.Type));
                return addr;
            }
            else if (_oper.IsArrMetadata)
            {
                return AsArrCommon().ArrRef;
            }
            else
            {
                assert(Debugger.IsAttached);
                return null!;
            }
        }
    }

    public bool InReg => RegTag is not GT_REGTAG_NONE;

    public bool IsBlkOp => _oper.IsStore && varTypeIsStruct(_type);

    public bool IsCnsNonZeroFltOrDbl => _oper.IsCnsFltOrDbl && !AsDblCon().IsBitwiseEqual(0);

    public bool IsCnsInitVal => _oper.IsCnsIntOrI || (_oper.IsInitVal && AsUnOp().Op1.Oper.IsCnsIntOrI);

    public bool IsContainableHWIntrinsic
    {
        get
        {
            if (!Configuration.FEATURE_HW_INTRINSICS)
            {
                return false;
            }

            var node = AsHWIntrinsic();
            if (Configuration.TARGET_XARCH)
            {
                return node.HWIntrinsicId switch {
                    NI_AVX512_ConvertToVector128UInt32 or
                    NI_AVX512_ConvertToVector128UInt32WithSaturation or
                    NI_AVX512_ConvertToVector256Int32 or
                    NI_AVX512_ConvertToVector256UInt32 => !varTypeIsFloating(node.SimdBaseType),

                    NI_X86Base_LoadAlignedVector128 or
                    NI_X86Base_LoadScalarVector128 or
                    NI_AVX_LoadAlignedVector256 or
                    NI_AVX512_LoadAlignedVector512 or
                    NI_Vector_ToScalar or
                    NI_X86Base_ConvertToInt32 or
                    NI_X86Base_ConvertToUInt32 or
                    NI_X86Base_Extract or
                    NI_X86Base_X64_ConvertToInt64 or
                    NI_X86Base_X64_ConvertToUInt64 or
                    NI_X86Base_X64_Extract or
                    NI_AVX_ExtractVector128 or
                    NI_AVX2_ConvertToInt32 or
                    NI_AVX2_ConvertToUInt32 or
                    NI_AVX2_ExtractVector128 or
                    NI_AVX512_ConvertToVector128Byte or
                    NI_AVX512_ConvertToVector128ByteWithSaturation or
                    NI_AVX512_ConvertToVector128Int16 or
                    NI_AVX512_ConvertToVector128Int16WithSaturation or
                    NI_AVX512_ConvertToVector128Int32 or
                    NI_AVX512_ConvertToVector128Int32WithSaturation or
                    NI_AVX512_ConvertToVector128SByte or
                    NI_AVX512_ConvertToVector128SByteWithSaturation or
                    NI_AVX512_ConvertToVector128UInt16 or
                    NI_AVX512_ConvertToVector128UInt16WithSaturation or
                    NI_AVX512_ConvertToVector256Byte or
                    NI_AVX512_ConvertToVector256ByteWithSaturation or
                    NI_AVX512_ConvertToVector256Int16 or
                    NI_AVX512_ConvertToVector256Int16WithSaturation or
                    NI_AVX512_ConvertToVector256Int32WithSaturation or
                    NI_AVX512_ConvertToVector256SByte or
                    NI_AVX512_ConvertToVector256SByteWithSaturation or
                    NI_AVX512_ConvertToVector256UInt16 or
                    NI_AVX512_ConvertToVector256UInt16WithSaturation or
                    NI_AVX512_ConvertToVector256UInt32WithSaturation or
                    NI_AVX512_ExtractVector128 or
                    NI_AVX512_ExtractVector256 or
                    NI_X86Base_LoadAndDuplicateToVector128 or
                    NI_X86Base_MoveAndDuplicate or
                    NI_AVX_BroadcastScalarToVector128 or
                    NI_AVX_BroadcastScalarToVector256 or
                    NI_AVX2_BroadcastScalarToVector128 or
                    NI_AVX2_BroadcastScalarToVector256 or
                    NI_AVX512_BroadcastScalarToVector512 => true,

                    NI_Vector_GetElement => node.SimdSize == 16,
                    _ => IsEmbeddedMaskingCompatible(),
                };
            }
            else if (Configuration.TARGET_ARM64)
            {
                return (node.HWIntrinsicId is NI_Sve_ConditionalSelect) || IsEmbeddedMaskingCompatible();
            }

            return false;
        }
    }

    /// <summary>check whether this tree node is a subcomponent of its parent for codegen purposes</summary>
    /// <returns>Returns true if there is no code generated explicitly for this node.</returns>
    /// <remarks>
    ///   <para>true essentially means it will be rolled into the code generation for the parent.</para>
    ///   <para>This method relies upon the value of the GTF_CONTAINED flag, therefore this method is only valid after Lowering.</para>
    ///   <para>Also note that register allocation or other subsequent phases may cause nodes to become contained (or not) and therefore this property may change.</para>
    /// </remarks>
    public bool IsContained
    {
        get
        {
            var result = ((_flags & GTF_CONTAINED) != 0);
            ValidateContainment(result);

            return result;
        }

        set
        {
            assert(IsValue);

            if (value)
            {
                _flags |= GTF_CONTAINED;
                assert(IsContained);
            }
            else
            {
                _flags &= ~GTF_CONTAINED;
                IsRegOptional = false;
            }
        }
    }

    public bool IsContainedFltOrDblImmed => IsContained && _oper.IsCnsFltOrDbl;

    public bool IsContainedIndir => IsContained && _oper.IsIndir;

    public bool IsContainedIntOrIImmed => IsContained && _oper.IsCnsIntOrI && !IsUsedFromSpillTemp;

    public bool IsCopyBlkOp => IsBlkOp && !IsInitBlkOp;

    /// <summary>whether this is a GT_COPY or GT_RELOAD of a multi-reg</summary>
    public bool IsCopyOrReloadOfMultiRegCall
    {
        get
        {
            var result = false;

            if (_oper.IsCopyOrReload)
            {
                result = AsUnOp().Op1.IsMultiRegCall;
            }
            return result;
        }
    }

    public bool IsFloatAllBitsSet => _oper.IsCnsFltOrDbl && AsDblCon().IsAllBitsSet;

    public bool IsFloatNaN => _oper.IsCnsFltOrDbl && AsDblCon().IsNaN;

    public bool IsFloatPositiveZero => _oper.IsCnsFltOrDbl && AsDblCon().IsPositiveZero;

    public bool IsFloatNegativeZero => _oper.IsCnsFltOrDbl && AsDblCon().IsNegativeZero;

    /// <summary>Check whether the operation contains an implicit indirection.</summary>
    public bool IsImplicitIndir => _oper switch {
        GT_LOCKADD => true,
        GT_XORR => true,
        GT_XAND => true,
        GT_XADD => true,
        GT_XCHG => true,
        GT_CMPXCHG => true,
        GT_BLK => true,
        GT_STORE_BLK => true,
        GT_BOX => true,
        GT_ARR_ELEM => true,
        GT_ARR_LENGTH => true,
        GT_MDARR_LENGTH => true,
        GT_MDARR_LOWER_BOUND => true,
        GT_INTRINSIC => AsIntrinsic().IntrinsicName is NI_System_Object_GetType,
        GT_HWINTRINSIC => Configuration.FEATURE_HW_INTRINSICS && AsHWIntrinsic().IsMemoryLoadOrStore,
        _ => false,
    };

    public bool IsIndirAddrMode
    {
        get
        {
            var result = false;

            if (_oper.IsIndir)
            {
                var indirAddr = AsIndir().Addr;
                result = indirAddr.Oper.IsAddrMode && indirAddr.IsContained;
            }

            return result;
        }
    }

    public bool IsInitBlkOp => IsBlkOp && (Data.Type is TYP_INT) && Data.SkipCopyOrReload.IsInitVal;

    public bool IsInvariant => Oper.IsConst || (Oper is GT_LCL_ADDR or GT_FTN_ADDR);

    public bool IsInitVal => IsIntegralConst(0) || Oper.IsInitVal;

    /// <summary>Is this node an integer constant that fits in a 32-bit signed integer</summary>
    public bool IsIntCnsFitsInI32 =>
        _oper.IsCnsIntOrI && (!Configuration.TARGET_64BIT || AsIntCon().FitsInI32);

    /// <summary>Determines whether the absolute value of an integral constant is the power of 2.</summary>
    public bool IsIntegralConstAbsPow2
    {
        get
        {
            var result = false;

            if (_oper.IsIntegralConst)
            {
                var value = AsIntConCommon().IntegralValue;
                result = (value == long.MinValue) || long.IsPow2(long.Abs(value));
            }

            return result;
        }
    }

    /// <summary>Determines whether an integral constant is the power of 2.</summary>
    public bool IsIntegralConstPow2 => _oper.IsIntegralConst && long.IsPow2(AsIntConCommon().IntegralValue);

    /// <summary>Determines whether the unsigned value of an integral constant is the power of 2.</summary>
    public bool IsIntegralConstUnsignedPow2 => _oper.IsIntegralConst && ulong.IsPow2(AsIntConCommon().UnsignedIntegralValue);

    /// <summary>Get the implicit-byref parameter local before its accesses have been morphed.</summary>
    public GenTreeLclVarCommon? IsImplicitByrefParameterValuePreMorph(Compiler compiler)
    {
        if (Configuration.FEATURE_IMPLICIT_BYREFS && !Configuration.TARGET_LOONGARCH64)
        {
            var local = Oper.IsLocal ? AsLclVarCommon() : null;
            if ((local is not null) && compiler.lvaIsImplicitByRefLocal(local.LclNum))
            {
                return local;
            }
        }
        return null;
    }

    /// <summary>Get the implicit-byref local and its complete address after morphing its accesses.</summary>
    public GenTreeLclVar? IsImplicitByrefParameterValuePostMorph(Compiler compiler, ref GenTree? address, ref target_ssize_t offset)
    {
        if (Configuration.FEATURE_IMPLICIT_BYREFS && !Configuration.TARGET_LOONGARCH64)
        {
            if (!Oper.IsLoad)
            {
                return null;
            }

            var innerAddress = AsIndir().Addr;
            address = innerAddress;
            compiler.gtPeelOffsets(ref innerAddress, out offset);
            if (innerAddress.Oper is GT_LCL_VAR)
            {
                var local = innerAddress.AsLclVar();
                if (compiler.lvaIsImplicitByRefLocal(local.LclNum))
                {
                    return local;
                }
            }
        }

        return null;
    }

    public bool IsLclVarAddr => (_oper is GT_LCL_ADDR) && (AsLclFld().LclOffs == 0);

    /// <summary>Get the array-address node beneath an optional constant offset.</summary>
    public bool IsArrayAddr([NotNullWhen(true)] out GenTreeArrAddr? arrayAddress)
    {
        var address = this;
        if ((address.Oper is GT_ADD) && address.AsOp().Op2.Oper.IsCnsIntOrI)
        {
            address = address.AsOp().Op1;
        }

        arrayAddress = address.Oper is GT_ARR_ADDR ? address.AsArrAddr() : null;
        return arrayAddress is not null;
    }

    public bool IsLirOp
    {
        get
        {
            if (!Configuration.DEBUG)
            {
                JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.LIRDiagnosticsAreOnlyAvailableInDebugBuilds);
            }

            return (_oper.DebugKind & DBK_NOTLIR) == 0;
        }
    }

    public bool IsMaskAllBitsSet => _oper.IsCnsMsk && AsMskCon().IsAllBitsSet;

    public bool IsMaskZero => _oper.IsCnsMsk && AsMskCon().IsZero;

    /// <summary>Indicates whether it is a memory op.</summary>
    /// <remarks>Right now it includes Indir and LclField ops.</remarks>
    public bool IsMemoryOp => _oper.IsTrueIndir || _oper.IsLclField;

    /// <summary>whether a call node returns its value in more than one register</summary>
    public bool IsMultiRegCall => _oper.IsCall && AsCall().HasMultiRegRetVal;

    public int GetRegisterDstCount(Compiler compiler)
    {
        assert(!IsContained);
        if (Configuration.FEATURE_MULTIREG_RET)
        {
            if (IsMultiRegCall)
            {
                return AsCall().ReturnTypeDesc.ReturnRegCount;
            }

            if (Configuration.TARGET_32BIT && Oper.IsMultiRegOp)
            {
                assert(Oper is GT_MUL_LONG);
                return 2;
            }
        }

        if (Oper.IsCopyOrReload)
        {
            return AsUnOp().Op1.GetRegisterDstCount(compiler);
        }

        if (Configuration.FEATURE_HW_INTRINSICS && Oper.IsHWIntrinsic &&
            HWIntrinsicInfo.IsMultiReg(AsHWIntrinsic().HWIntrinsicId))
        {
            return HWIntrinsicInfo.GetMultiRegCount(AsHWIntrinsic().HWIntrinsicId);
        }

        if (IsMultiRegStoreLclVar)
        {
            return AsLclVar().GetFieldCount(compiler);
        }

        assert(!IsMultiRegNode);
        return IsValue ? 1 : 0;
    }

    /// <summary>whether a node returning its value in more than one register</summary>
    /// <remarks>
    ///   <para>All targets that support multi-reg ops of any kind also support multi-reg return values for calls.</para>
    ///   <para>Should that change with a future target, this method will need to change accordingly.</para>
    /// </remarks>
    public bool IsMultiRegNode
    {
        get
        {
            if (Configuration.FEATURE_MULTIREG_RET)
            {
                if (IsMultiRegCall)
                {
                    return true;
                }

                if (Configuration.TARGET_32BIT && Oper.IsMultiRegOp)
                {
                    return AsMultiRegOp().RegCount > 1;
                }
            }

            if (_oper.IsCopyOrReload)
            {
                return true;
            }

            if (Configuration.FEATURE_HW_INTRINSICS && _oper.IsHWIntrinsic)
            {
                return HWIntrinsicInfo.IsMultiReg(AsHWIntrinsic().HWIntrinsicId);
            }

            return IsMultiRegStoreLclVar;
        }
    }

    /// <summary>whether a local var node defines multiple registers</summary>
    public bool IsMultiRegStoreLclVar => _oper is GT_STORE_LCL_VAR && AsLclVar().IsMultiRegStore;

    public bool IsNothingNode => _oper is GT_NOP;

    public bool IsPartOfAddressMode => (_oper is GT_ADD or GT_MUL or GT_LSH or GT_CAST) && ((_flags & GTF_ADDRMODE_NO_CSE) is not 0);

    public bool IsPhiDefn
    {
        get
        {
            var result = false;

            if (_oper is GT_STORE_LCL_VAR)
            {
                result = AsLclVar().Data.Oper is GT_PHI;
            }
            return result;
        }
    }

    /// <summary>indicates that codegen can still generate code even if it isn't allocated a register.</summary>
    public bool IsRegOptional
    {
        get
        {
            return (_lirFlags & LIR.Flags.RegOptional) != 0;
        }

        set
        {
            _lirFlags = (_lirFlags & ~LIR.Flags.RegOptional) | (value ? LIR.Flags.RegOptional : 0);
        }
    }

    /// <summary>This can be extended to non-constant nodes, but not to local or indir nodes.</summary>
    public bool IsReuseRegVal
    {
        get
        {
            return _oper.IsConst && ((_flags & GTF_REUSE_REG_VAL) is not 0);
        }

        set
        {
            assert(_oper.IsConst);
            _flags = (_flags & ~GTF_REUSE_REG_VAL) | (value ? GTF_REUSE_REG_VAL : GTF_EMPTY);
        }
    }

    public bool IsReverseOp
    {
        get
        {
            return (_flags & GTF_REVERSE_OPS) != 0;
        }

        set
        {
            _flags = (_flags & ~GTF_REVERSE_OPS) | (value ? GTF_REVERSE_OPS : GTF_EMPTY);
        }
    }

    public bool IsUnusedValue
    {
        get
        {
            return (_lirFlags & LIR.Flags.UnusedValue) != 0;
        }

        set
        {
            if (value)
            {
                _lirFlags |= LIR.Flags.UnusedValue;
                IsContained = false;
            }
            else
            {
                _lirFlags &= ~LIR.Flags.UnusedValue;
            }
        }
    }

    public bool IsUsedFromMemory
    {
        get
        {
            var result = false;

            if (IsContained)
            {
                var oper = _oper;

                if (IsMemoryOp)
                {
                    result = true;
                }
                else if ((oper is GT_LCL_VAR) || oper.IsCnsFltOrDbl)
                {
                    result = true;
                }

                else if (Configuration.FEATURE_SIMD && _oper.IsCnsVec)
                {
                    result = true;
                }
                else if (_oper.IsCnsMsk)
                {
                    result = true;
                }
            }

            if (!result)
            {
                result = IsUsedFromSpillTemp;
            }
            return result;
        }
    }

    public bool IsUsedFromReg => !IsContained && !IsUsedFromSpillTemp;

    // If spilled and no reg at use, then it is used from the spill temp location rather than being reloaded.
    public bool IsUsedFromSpillTemp => (_flags & (GTF_SPILLED | GTF_NOREG_AT_USE)) == (GTF_SPILLED | GTF_NOREG_AT_USE);

    public bool IsValue
    {
        get
        {
            var result = true;
            var oper = _oper;

            if ((oper.Kind & GTK_NOVALUE) != 0)
            {
                result = false;
            }
            else if (_type is TYP_VOID)
            {
                // These are the only operators which can produce either VOID or non-VOID results.
                assert((oper is GT_NOP or GT_COMMA) || oper.IsCall || oper.IsCompare || oper.IsLong || oper.IsHWIntrinsic ||
                    (Configuration.FEATURE_SIMD && oper.IsCnsVec) || oper.IsCnsMsk);
                result = false;
            }

            return result;
        }
    }

    public bool IsCommutativeHWIntrinsic
    {
        get
        {
            assert(Oper.IsHWIntrinsic);
            if (!Configuration.FEATURE_HW_INTRINSICS)
            {
                return false;
            }

            var node = AsHWIntrinsic();
            var id = node.HWIntrinsicId;
            if (HWIntrinsicInfo.IsCommutative(id))
            {
                return true;
            }

            if (HWIntrinsicInfo.IsMaybeCommutative(id))
            {
                switch (id)
                {
                    case NI_X86Base_MultiplyAddAdjacent when Configuration.TARGET_XARCH:
                    case NI_AVX2_MultiplyAddAdjacent when Configuration.TARGET_XARCH:
                    case NI_AVX512_MultiplyAddAdjacent when Configuration.TARGET_XARCH:
                    {
                        return !varTypeIsShort(node.SimdBaseType);
                    }

                    case NI_X86Base_Max when Configuration.TARGET_XARCH:
                    case NI_X86Base_Min when Configuration.TARGET_XARCH:
                    case NI_AVX512_Max when Configuration.TARGET_XARCH:
                    case NI_AVX512_Min when Configuration.TARGET_XARCH:
                    {
                        return !varTypeIsFloating(node.SimdBaseType);
                    }

                    case NI_AVX_Max when Configuration.TARGET_XARCH:
                    case NI_AVX_Min when Configuration.TARGET_XARCH:
                    {
                        return false;
                    }

                    case NI_AVX512_Add when Configuration.TARGET_XARCH:
                    case NI_AVX512_Multiply when Configuration.TARGET_XARCH:
                    case NI_AVX2_MultiplyNoFlags when Configuration.TARGET_XARCH:
                    case NI_AVX2_X64_MultiplyNoFlags when Configuration.TARGET_XARCH:
                    {
                        return node.Operands.Length == 2;
                    }
                    default:
                    {
                        unreached();
                        break;
                    }
                }
            }
            return false;
        }
    }

    public bool IsVectorAllBitsSet => Configuration.FEATURE_SIMD && _oper.IsCnsVec && AsVecCon().IsAllBitsSet;

    public bool IsVectorCreate => Configuration.FEATURE_SIMD && _oper.IsHWIntrinsic && AsHWIntrinsic().IsCreate;

    public bool IsVectorZero => Configuration.FEATURE_SIMD && _oper.IsCnsVec && AsVecCon().IsZero;

    public bool IsZeroForSelect => IsVectorZero || IsMaskZero;

    public GenTree? Next
    {
        get
        {
            return _next;
        }

        set
        {
            _next = value;
        }
    }

    public genTreeOps Oper => _oper;

    public bool OperIs(genTreeOps oper)
    {
        return Oper == oper;
    }

    public bool OperIs(genTreeOps first, genTreeOps second)
    {
        return OperIs(first) || OperIs(second);
    }

    public static bool OperIsCmpCompare(genTreeOps oper)
    {
        return oper is GT_EQ or GT_NE or GT_LT or GT_LE or GT_GE or GT_GT;
    }

    public bool OperIsCmpCompare()
    {
        return OperIsCmpCompare(Oper);
    }

    public GenTreeOperandsList Operands => new GenTreeOperandsList(this);

    public GenTree? Prev
    {
        get
        {
            return _prev;
        }

        set
        {
            _prev = value;
        }
    }

    public regNumber Reg => (_regTag is not GT_REGTAG_NONE) ? RegNum : REG_NA;

    public regNumber RegNum
    {
        get
        {
            if (Configuration.DEBUG)
            {
                // TODO-Cleanup: get rid of the NONE case, and fix everyplace that reads undefined values
                assert((_regTag is GT_REGTAG_NONE) || genIsValidReg(_regNum) || (_regNum == REG_NA));
            }
            return _regNum;
        }

        set
        {
            _ = genIsValidReg(value);
            _regNum = value;

            if (Configuration.DEBUG)
            {
                _regTag = GT_REGTAG_REG;
            }
        }
    }

    public bool RequiresAsgFlag => _oper switch {
        GT_STORE_LCL_VAR => true,
        GT_STORE_LCL_FLD => true,
        GT_STORE_LCL_VARS => true,
        GT_MEMORYBARRIER => true,
        GT_LOCKADD => true,
        GT_XAND => true,
        GT_XORR => true,
        GT_XADD => true,
        GT_XCHG => true,
        GT_CMPXCHG => true,
        GT_STOREIND => true,
        GT_STORE_BLK => true,
        GT_CALL => AsCall().IsOptimizingRetBufAsLocal ||
            (AsCall().IsAsync && AsCall().GetAsyncInfo().DefinesResumedIndicator),
        GT_HWINTRINSIC => Configuration.FEATURE_HW_INTRINSICS && AsHWIntrinsic().IsMemoryStoreOrBarrier,
        _ => false,
    };

    /// <summary>If the given tree is a scaled index (i.e. "op * 4" or "op &lt;&lt; 2") that does not require an overflow check, returns the multiplier: 2, 4, or 8; otherwise returns 0. Note that "1" is never returned.</summary>
    [SuppressMessage(
        "Design",
        "CA1065:Do not raise exceptions in unexpected locations",
        Justification = "Target-specific scale-index operations must fail when used on another target.")]
    public int ScaledIndex
    {
        get
        {
            switch (_oper)
            {
                case GT_MUL:
                {
                    var op = AsOp();
                    return (HasOverflowCheck || op.Op1.Oper.IsCnsIntOrI) ? 0 : op.Op2.ScaleIndexMul;
                }

                case GT_SLLI_UW:
                {
                    if (!Configuration.TARGET_RISCV64)
                    {
                        FatalJitException.ThrowFatalJitException(
        CORJIT_INTERNALERROR,
        FatalJitErrorCode.GTSLLIUWScaleIndexHandlingIsOnlySupportedOnRISCV64
    );
                        return default!;
                    }
                    goto case GT_LSH;
                }

                case GT_LSH:
                {
                    var op = AsOp();
                    return op.Op1.Oper.IsCnsIntOrI ? 0 : op.Op2.ScaleIndexShf;
                }

                default:
                {
                    assert(Debugger.IsAttached, "GenTree.ScaledIndex called with illegal gtOper");
                    break;
                }
            }

            return 0;
        }
    }

    /// <summary>If the given tree is an integer constant that can be used in a scaled index address mode as a multiplier(e.g. "[4*index]"), then return the scale factor: 2, 4, or 8. Otherwise, return 0. Note that we never return 1, to match the behavior of GetScaleIndexShf().</summary>
    public int ScaleIndexMul
    {
        get
        {
            if (_oper.IsCnsIntOrI)
            {
                var iconValue = AsIntCon().IconValue;

                if (jitIsScaleIndexMul(iconValue) && (iconValue is not 1))
                {
                    return (int)(iconValue);
                }
            }
            return 0;
        }
    }

    /// <summary>If the given tree is the right-hand side of a left shift (that is, 'y' in the tree 'x' &lt;&lt; 'y'), and it is an integer constant that can be used in a scaled index address mode as a multiplier(e.g. "[4*index]"), then return the scale factor: 2, 4, or 8. Otherwise, return 0.</summary>
    public int ScaleIndexShf
    {
        get
        {
            if (_oper.IsCnsIntOrI)
            {
                var iconValue = AsIntCon().IconValue;

                if (jitIsScaleIndexShift(iconValue))
                {
                    return 1 << (int)(iconValue);
                }
            }
            return 0;
        }
    }

    public GenTree SkipCopyOrReload
    {
        get
        {
            var result = this;

            if (_oper.IsCopyOrReload)
            {
                var op1 = AsUnOp().Op1;
                assert(!op1._oper.IsCopyOrReload);
                result = op1;
            }

            return result;
        }
    }

    /// <summary>Check whether the operation supports the GTF_ORDER_SIDEEFF flag.</summary>
    /// <returns>True if the given operator supports GTF_ORDER_SIDEEFF.</returns>
    /// <remarks>A node will still have this flag set if an operand has it set, even if the parent does not support it. This situation indicates that reordering the parent may be ok as long as it does not break ordering dependencies of the operand.</remarks>
    public bool SupportsOrderingSideEffect()
    {
        if (_type is TYP_BYREF)
        {
            // Forming byrefs may only be legal due to previous checks.
            return true;
        }

        return _oper switch {
            GT_ARR_LENGTH => true,
            GT_MDARR_LENGTH => true,
            GT_MDARR_LOWER_BOUND => true,
            GT_ARR_ADDR => true,
            GT_BOUNDS_CHECK => true,
            GT_IND => true,
            GT_BLK => true,
            GT_STOREIND => true,
            GT_NULLCHECK => true,
            GT_STORE_BLK => true,
            GT_XADD => true,
            GT_XORR => true,
            GT_XAND => true,
            GT_XCHG => true,
            GT_LOCKADD => true,
            GT_CMPXCHG => true,
            GT_HWINTRINSIC when Configuration.FEATURE_HW_INTRINSICS =>
                HWIntrinsicInfo.IsVectorGetElement(AsHWIntrinsic().HWIntrinsicId) ||
                (AsHWIntrinsic().HWIntrinsicId is NI_Vector_WithElement),
            GT_MEMORYBARRIER => true,
            // Proven-safe division must remain below the checks that established
            // GTF_DIV_MOD_NO_BY_ZERO and, for signed operations, GTF_DIV_MOD_NO_OVERFLOW.
            GT_DIV => true,
            GT_UDIV => true,
            GT_MOD => true,
            GT_UMOD => true,
            GT_CATCH_ARG => true,
            GT_ASYNC_CONTINUATION => true,
            GT_RETURN_SUSPEND => true,
            GT_PATCHPOINT => true,
            GT_PATCHPOINT_FORCED => true,
            GT_NONLOCAL_JMP => true,
            GT_SWIFT_ERROR => Configuration.SWIFT_SUPPORT,
            _ => false,
        };
    }

    public int TreeId => _treeId;

    public var_types Type
    {
        get
        {
            return _type;
        }

        set
        {
            _type = value;
        }
    }

    public GenTreeUseEdgesList UseEdges => new GenTreeUseEdgesList(this);

    protected internal GenTreeFlags Flags
    {
        get
        {
            return _flags;
        }

        set
        {
            _flags = value;
        }
    }

    internal ref GenTreeFlags FlagsRef => ref _flags;

    public static unsafe bool Compare(GenTree? op1, GenTree? op2, bool swapOk = false)
    {
    AGAIN:
        if (op1 is null)
        {
            return op2 is null;
        }

        if (op2 is null)
        {
            return false;
        }

        if (op1 == op2)
        {
            return true;
        }

        var oper = op1.Oper;

        if ((oper != op2.Oper) || (op1.Type != op2.Type) ||
            (op1.HasOverflowCheckEx != op2.HasOverflowCheckEx) ||
            ((op1.Flags & GTF_UNSIGNED) != (op2.Flags & GTF_UNSIGNED)))
        {
            return false;
        }

        if (oper is GT_MOD or GT_UMOD or GT_DIV or GT_UDIV)
        {
            const GenTreeFlags flags = GTF_DIV_MOD_NO_BY_ZERO | GTF_DIV_MOD_NO_OVERFLOW;

            if ((op1.Flags & flags) != (op2.Flags & flags))
            {
                return false;
            }
        }

        if (oper.IsCompare && ((op1.Flags & GTF_RELOP_NAN_UN) != (op2.Flags & GTF_RELOP_NAN_UN)))
        {
            return false;
        }

        if (oper.IsIndirOrArrMetaData && ((op1.Flags & GTF_IND_FLAGS) != (op2.Flags & GTF_IND_FLAGS)))
        {
            return false;
        }

        if (oper.IsConst)
        {
            if (oper is GT_CNS_INT)
            {
                var intCon1 = op1.AsIntCon();
                var intCon2 = op2.AsIntCon();

                return (intCon1.IconValue == intCon2.IconValue) &&
                       (intCon1.FieldSeq == intCon2.FieldSeq) &&
                       ((op1.Flags & GTF_ICON_HDL_MASK) == (op2.Flags & GTF_ICON_HDL_MASK)) &&
                       (!intCon1.IsIconHandle() || (intCon1.CompileTimeHandle == intCon2.CompileTimeHandle));
            }

            return oper switch {
                GT_CNS_LNG => op1.AsLngCon().LconValue == op2.AsLngCon().LconValue,
                GT_CNS_DBL => op1.AsDblCon().IsBitwiseEqual(op2.AsDblCon()),
                GT_CNS_STR => (op1.AsStrCon().SconCpx == op2.AsStrCon().SconCpx) &&
                              (op1.AsStrCon().ScpHnd == op2.AsStrCon().ScpHnd),
                GT_CNS_VEC when Configuration.FEATURE_SIMD => GenTreeVecCon.Equals(op1.AsVecCon(), op2.AsVecCon()),
                GT_CNS_MSK => GenTreeMskCon.Equals(op1.AsMskCon(), op2.AsMskCon()),
                _ => false,
            };
        }

        if (oper.IsLeaf)
        {
            switch (oper)
            {
                case GT_LCL_FLD:
                {
                    if (op1.AsLclFld().Layout != op2.AsLclFld().Layout)
                    {
                        return false;
                    }

                    goto case GT_LCL_ADDR;
                }

                case GT_LCL_ADDR:
                {
                    if (op1.AsLclFld().LclOffs != op2.AsLclFld().LclOffs)
                    {
                        return false;
                    }

                    goto case GT_LCL_VAR;
                }

                case GT_LCL_VAR:
                {
                    return op1.AsLclVarCommon().LclNum == op2.AsLclVarCommon().LclNum;
                }

                case GT_ASYNC_RESUME_INFO:
                case GT_CONTINUATION_MEMBER_OFFSET:
                {
                    return op1.AsVal().Val1 == op2.AsVal().Val1;
                }

                case GT_NOP:
                case GT_LABEL:
                case GT_FTN_ENTRY:
                case GT_SWIFT_ERROR:
                case GT_GCPOLL:
                case GT_WASM_THROW_REF:
                {
                    return true;
                }

                default:
                {
                    return false;
                }
            }
        }

        if (oper.IsUnary)
        {
            if (oper is GT_IND)
            {
                // Struct indirections need contextual layout information.
                if (op1.Type is TYP_STRUCT)
                {
                    return false;
                }
            }

            if (oper.IsExOp)
            {
                switch (oper)
                {
                    case GT_STORE_LCL_FLD:
                    {
                        if ((op1.AsLclFld().LclOffs != op2.AsLclFld().LclOffs) ||
                            (op1.AsLclFld().Layout != op2.AsLclFld().Layout))
                        {
                            return false;
                        }

                        goto case GT_STORE_LCL_VAR;
                    }

                    case GT_STORE_LCL_VAR:
                    {
                        if (op1.AsLclVarCommon().LclNum != op2.AsLclVarCommon().LclNum)
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_STORE_LCL_VARS:
                    {
                        var first = op1.AsStoreLclVars();
                        var second = op2.AsStoreLclVars();
                        if (first.Count != second.Count)
                        {
                            return false;
                        }

                        for (var index = 0; index < first.Count; index++)
                        {
                            var firstDestination = first.GetDestination(index);
                            var secondDestination = second.GetDestination(index);
                            if ((firstDestination.LclNum != secondDestination.LclNum) ||
                                (firstDestination.Offset != secondDestination.Offset))
                            {
                                return false;
                            }
                        }

                        break;
                    }

                    case GT_ARR_LENGTH:
                    {
                        if (op1.AsArrLen().ArrLenOffset != op2.AsArrLen().ArrLenOffset)
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_MDARR_LENGTH:
                    case GT_MDARR_LOWER_BOUND:
                    {
                        if ((op1.AsMDArr().Dim != op2.AsMDArr().Dim) || (op1.AsMDArr().Rank != op2.AsMDArr().Rank))
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_CAST:
                    {
                        if (op1.AsCast().CastType != op2.AsCast().CastType)
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_BLK:
                    {
                        if (op1.AsBlk().Layout != op2.AsBlk().Layout)
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_FIELD_ADDR:
                    {
                        if (op1.AsFieldAddr().FldHnd != op2.AsFieldAddr().FldHnd)
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_ARR_ADDR:
                    {
                        if ((op1.AsArrAddr().ElemType != op2.AsArrAddr().ElemType) ||
                            (op1.AsArrAddr().ElemClassHandle != op2.AsArrAddr().ElemClassHandle) ||
                            (op1.AsArrAddr().FirstElemOffset != op2.AsArrAddr().FirstElemOffset) ||
                            ((op1.Flags & GTF_ARR_ADDR_NONNULL) != (op2.Flags & GTF_ARR_ADDR_NONNULL)))
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_BOX:
                    {
                        var box1 = op1.AsBox();
                        var box2 = op2.AsBox();

                        if (!ReferenceEquals(box1.DefStmtWhenInlinedBoxValue, box2.DefStmtWhenInlinedBoxValue) ||
                            !ReferenceEquals(box1.CopyStmtWhenInlinedBoxValue, box2.CopyStmtWhenInlinedBoxValue))
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_RUNTIMELOOKUP:
                    {
                        break;
                    }

                    default:
                    {
                        assert(false, "unexpected unary ExOp operator");
                        break;
                    }
                }
            }

            // Native comparison does not propagate swapOK through unary nodes.
            return Compare(op1.AsUnOp().Op1, op2.AsUnOp().Op1);
        }

        if (oper.IsBinary)
        {
            if (oper.IsExOp)
            {
                switch (oper)
                {
                    case GT_STORE_BLK:
                    {
                        if (op1.AsBlk().Layout != op2.AsBlk().Layout)
                        {
                            return false;
                        }

                        goto case GT_STOREIND;
                    }

                    case GT_STOREIND:
                    {
                        break;
                    }

                    case GT_INTRINSIC:
                    {
                        if (op1.AsIntrinsic().IntrinsicName != op2.AsIntrinsic().IntrinsicName)
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_LEA:
                    {
                        if ((op1.AsAddrMode().Scale != op2.AsAddrMode().Scale) ||
                            (op1.AsAddrMode().Offset != op2.AsAddrMode().Offset))
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_BOUNDS_CHECK:
                    {
                        if (op1.AsBoundsChk().ThrowKind != op2.AsBoundsChk().ThrowKind)
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_INDEX_ADDR:
                    {
                        const GenTreeFlags flags = GTF_INX_RNGCHK | GTF_INX_ADDR_NONNULL;

                        if ((op1.AsIndexAddr().ElemSize != op2.AsIndexAddr().ElemSize) ||
                            (op1.AsIndexAddr().ElemType != op2.AsIndexAddr().ElemType) ||
                            (op1.AsIndexAddr().StructElemClass != op2.AsIndexAddr().StructElemClass) ||
                            (op1.AsIndexAddr().LenOffset != op2.AsIndexAddr().LenOffset) ||
                            (op1.AsIndexAddr().ElemOffset != op2.AsIndexAddr().ElemOffset) ||
                            ((op1.Flags & flags) != (op2.Flags & flags)))
                        {
                            return false;
                        }

                        break;
                    }

                    case GT_QMARK:
                    {
                        break;
                    }

                    default:
                    {
                        assert(false, "unexpected binary ExOp operator");
                        break;
                    }
                }
            }

            var first = op1.AsOp();
            var second = op2.AsOp();

            if (first.Op2 is not null)
            {
                if (!Compare(first.Op1, second.Op1, swapOk))
                {
                    if (swapOk && oper.IsCommutative &&
                        (((first.Op1.Flags | first.Op2.Flags | second.Op1.Flags | second.Op2.Flags) & GTF_ALL_EFFECT) == 0) &&
                        Compare(first.Op1, second.Op2, swapOk))
                    {
                        op1 = first.Op2;
                        op2 = second.Op1;
                        goto AGAIN;
                    }

                    return false;
                }

                op1 = first.Op2;
                op2 = second.Op2;
            }
            else
            {
                op1 = first.Op1;
                op2 = second.Op1;
            }

            goto AGAIN;
        }

        switch (oper)
        {
            case GT_CALL:
            {
                return GenTreeCall.Equals(op1.AsCall(), op2.AsCall());
            }

            case GT_HWINTRINSIC when Configuration.FEATURE_HW_INTRINSICS:
            {
                return GenTreeHWIntrinsic.Equals(op1.AsHWIntrinsic(), op2.AsHWIntrinsic());
            }

            case GT_ARR_ELEM:
            {
                var arr1 = op1.AsArrElem();
                var arr2 = op2.AsArrElem();

                if ((arr1.ArrRank != arr2.ArrRank) || (arr1.ArrElemSize != arr2.ArrElemSize))
                {
                    return false;
                }

                for (var dim = 0; dim < arr1.ArrRank; dim++)
                {
                    if (!Compare(arr1.ArrInds[dim], arr2.ArrInds[dim]))
                    {
                        return false;
                    }
                }

                op1 = arr1.ArrObj;
                op2 = arr2.ArrObj;

                goto AGAIN;
            }

            case GT_PHI:
            {
                return GenTreePhi.Equals(op1.AsPhi(), op2.AsPhi());
            }

            case GT_FIELD_LIST:
            {
                return GenTreeFieldList.Equals(op1.AsFieldList(), op2.AsFieldList());
            }

            case GT_CMPXCHG:
            {
                return Compare(op1.AsCmpXchg().Addr, op2.AsCmpXchg().Addr) &&
                       Compare(op1.AsCmpXchg().Data, op2.AsCmpXchg().Data) &&
                       Compare(op1.AsCmpXchg().Comparand, op2.AsCmpXchg().Comparand);
            }

            case GT_SELECT_NEG:
            case GT_SELECT_INV:
            case GT_SELECT_INC:
            case GT_SELECT:
            case GT_WASM_SELECT:
            {
                return GenTreeConditional.Equals(op1.AsConditional(), op2.AsConditional());
            }

            default:
            {
                assert(false, "unexpected operator");
                return false;
            }
        }
    }

    public static void InitNodeSize()
    {
        // Managed GenTree nodes are individually allocated objects, so native arena-size classes do not apply.
    }

    public void AddAllEffectsFlags(GenTree source)
    {
        AddAllEffectsFlags(source.Flags & GTF_ALL_EFFECT);
    }

    public void AddAllEffectsFlags(GenTreeFlags sourceFlags)
    {
        assert((sourceFlags & ~GTF_ALL_EFFECT) == 0);
        _flags |= sourceFlags;
    }

    public void ChangeType(var_types newType)
    {
        var oldType = _type;
        _type = newType;

        var node = this;

        while (node.Oper is GT_COMMA)
        {
            node = node.AsOp().Op2;

            if (node._type != newType)
            {
                assert(node._type == oldType);
                node._type = newType;
            }
        }
    }

    public void ClearAssertion() => _assertionInfo.Clear();

    public void ClearRegNum()
    {
        _regNum = REG_NA;

        if (Configuration.DEBUG)
        {
            _regTag = GT_REGTAG_NONE;
        }
    }

    /// <summary>Optimized copy function, to avoid the SetCosts() function comparisons, and make it more clear that a node copy is happening.</summary>
    /// <param name="tree"></param>
    public void CopyCosts(GenTree tree)
    {
        if (Configuration.DEBUG)
        {
            assert(tree._costsInitialized);
        }
        CopyCostsRaw(tree);
    }

    /// <summary>Same as CopyCosts, but avoids asserts if the costs we are copying have not been initialized.</summary>
    /// <param name="tree"></param>
    /// <remarks>
    ///   <para>This is because the importer, for example, clones nodes, before these costs have been initialized.</para>
    ///   <para>Note that we directly access the 'tree' costs, not going through the accessor functions (either directly or through the properties).</para>
    /// </remarks>
    public void CopyCostsRaw(GenTree tree)
    {
        assert(tree._oper == _oper);

        if (Configuration.DEBUG)
        {
            _costsInitialized = tree._costsInitialized;
        }

        _costEx = tree._costEx;
        _costSz = tree._costSz;
    }

    /// <summary>Copy the _gtRegNum/gtRegTag fields.</summary>
    /// <param name="tree">GenTree node from which to copy</param>
    public void CopyReg(GenTree tree)
    {
        _regNum = tree._regNum;

        if (Configuration.DEBUG)
        {
            _regTag = tree._regTag;
        }

        if (_oper is GT_CALL)
        {
            assert(tree._oper is GT_CALL);
            AsCall().CopyOtherRegs(tree.AsCall());
        }
        else if (_oper.IsCopyOrReload)
        {
            AsCopyOrReload().CopyOtherRegs(tree.AsCopyOrReload());
        }
    }

    public static int gtDispFlags(GenTreeFlags flags)
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.TreeFlagDiagnosticsAreOnlyAvailableInDebugBuilds);
        }

        // the "baseline" number of flag characters displayed
        var charsDisplayed = 10;

        jitprintf($"{(((flags & GTF_ASG) is not 0) ? 'A' : (((flags & GTF_CONTAINED) is not 0) ? 'c' : '-'))}");
        jitprintf($"{(((flags & GTF_CALL) is not 0) ? 'C' : '-')}");
        jitprintf($"{(((flags & GTF_EXCEPT) is not 0) ? 'X' : '-')}");
        jitprintf($"{(((flags & GTF_GLOB_REF) is not 0) ? 'G' : '-')}");

        jitprintf($"{(((flags & GTF_ORDER_SIDEEFF) is not 0) ? 'O' : '-')}");
        jitprintf($"{(((flags & GTF_COLON_COND) is not 0) ? '?' : '-')}");

        // N is for No cse, H is for Hoist this expr
        jitprintf($"{(((flags & GTF_DONT_CSE) is not 0) ? 'N' : ((flags & GTF_MAKE_CSE) is not 0) ? 'H' : '-')}");
        jitprintf($"{(((flags & GTF_REVERSE_OPS) is not 0) ? 'R' : '-')}");

        jitprintf($"{(((flags & GTF_UNSIGNED) is not 0) ? 'U' : '-')}");

        // Both GTF_SPILL and GTF_SPILLED: '#'
        //               Only GTF_SPILLED: 'z'
        //                 Only GTF_SPILL: 'Z'
        jitprintf($"{(((flags & (GTF_SPILL | GTF_SPILLED)) == (GTF_SPILL | GTF_SPILLED)) ? '#' : (((flags & GTF_SPILLED) is not 0) ? 'z' : (((flags & GTF_SPILL) is not 0) ? 'Z' : '-')))}");

        return charsDisplayed;
    }

    /// <summary>Get exception set this tree may throw.</summary>
    /// <param name="comp">Compiler instance</param>
    /// <returns>A bit set of exceptions this tree may throw.</returns>
    /// <remarks>The ExceptionSetFlags.UnknownException must generally be handled specially by the consumer; when it is present it means we can say nothing precise about the thrown exceptions.</remarks>
    public ExceptionSetFlags Exceptions(Compiler comp)
    {
        switch (_oper)
        {
            case GT_ADD:
            case GT_SUB:
            case GT_MUL:
            case GT_CAST:
            case GT_ADD_HI when Configuration.TARGET_32BIT:
            case GT_SUB_HI when Configuration.TARGET_32BIT:
            {
                return HasOverflowCheck ? ExceptionSetFlags.OverflowException : ExceptionSetFlags.None;
            }

            case GT_MOD:
            case GT_DIV:
            case GT_UMOD:
            case GT_UDIV:
            {
                if (varTypeIsFloating(Type))
                {
                    return ExceptionSetFlags.None;
                }

                var exSetFlags = ExceptionSetFlags.None;
                var op = AsOp();

                if (((_flags & GTF_DIV_MOD_NO_BY_ZERO) == 0) && !op.Op2.SkipCopyOrReload.IsNeverZero())
                {
                    exSetFlags |= ExceptionSetFlags.DivideByZeroException;
                }

                if ((_oper is GT_DIV or GT_MOD) && op.CanDivOrModPossiblyOverflow(comp))
                {
                    exSetFlags |= ExceptionSetFlags.ArithmeticException;
                }
                return exSetFlags;
            }

            case GT_INTRINSIC:
            {
                // If this is an intrinsic that represents the object.GetType(), it can throw an NullReferenceException.
                if (AsIntrinsic().IntrinsicName == NI_System_Object_GetType)
                {
                    return ExceptionSetFlags.NullReferenceException;
                }
                if (AsIntrinsic().IntrinsicName == NI_PRIMITIVE_Log2)
                {
                    return ExceptionSetFlags.UnknownException;
                }
                return ExceptionSetFlags.None;
            }

            case GT_CALL:
            {
                return AsCall().CallExceptions();
            }

            case GT_LOCKADD:
            case GT_XAND:
            case GT_XORR:
            case GT_XADD:
            case GT_XCHG:
            case GT_CMPXCHG:
            case GT_IND:
            case GT_STOREIND:
            case GT_BLK:
            case GT_NULLCHECK:
            case GT_STORE_BLK:
            case GT_ARR_LENGTH:
            case GT_MDARR_LENGTH:
            case GT_MDARR_LOWER_BOUND:
            {
                return IndirMayFault(comp) ? ExceptionSetFlags.NullReferenceException : ExceptionSetFlags.None;
            }

            case GT_ARR_ELEM:
            {
                if (comp.fgAddrCouldBeNull(AsArrElem().ArrObj))
                {
                    return ExceptionSetFlags.NullReferenceException | ExceptionSetFlags.IndexOutOfRangeException;
                }
                return ExceptionSetFlags.IndexOutOfRangeException;
            }

            case GT_FIELD_ADDR:
            {
                var fieldAddr = AsFieldAddr();

                if (fieldAddr.IsInstance && comp.fgAddrCouldBeNull(fieldAddr.FldObj))
                {
                    return ExceptionSetFlags.NullReferenceException;
                }
                return ExceptionSetFlags.None;
            }

            case GT_BOUNDS_CHECK:
            {
                switch (AsBoundsChk().ThrowKind)
                {
                    case SCK_RNGCHK_FAIL:
                    {
                        return ExceptionSetFlags.IndexOutOfRangeException;
                    }

                    case SCK_ARG_EXCPN:
                    {
                        return ExceptionSetFlags.ArgumentException;
                    }

                    case SCK_ARG_RNG_EXCPN:
                    {
                        return ExceptionSetFlags.ArgumentOutOfRangeException;
                    }

                    default:
                    {
                        unreached();
                        return ExceptionSetFlags.None;
                    }
                }
            }

            case GT_INDEX_ADDR:
            {
                return ExceptionSetFlags.NullReferenceException | ExceptionSetFlags.IndexOutOfRangeException;
            }

            case GT_CKFINITE:
            {
                return ExceptionSetFlags.ArithmeticException;
            }

            case GT_WASM_THROW_REF when Configuration.TARGET_WASM:
            {
                return ExceptionSetFlags.UnknownException;
            }

            case GT_HWINTRINSIC when Configuration.FEATURE_HW_INTRINSICS:
            {
                var hwintrinsic = AsHWIntrinsic();

                if (hwintrinsic.IsUserCall)
                {
                    return ExceptionSetFlags.UnknownException;
                }

                var flags = ExceptionSetFlags.None;

                if (hwintrinsic.IsMemoryLoadOrStore)
                {
                    // TODO-CQ: We should use comp.fgAddrCouldBeNull on the address operand
                    // to determine if this can actually produce an NRE or not
                    flags |= ExceptionSetFlags.NullReferenceException;
                }

                if (Configuration.TARGET_XARCH)
                {
                    var intrinsicId = hwintrinsic.HWIntrinsicId;

                    if (intrinsicId is NI_Vector_op_Division)
                    {
                        // We currently don't try to avoid setting these flags and GTF_EXCEPT when
                        // we know that the operation in fact cannot overflow/divide by zero.
                        assert(varTypeIsInt(hwintrinsic.SimdBaseType));
                        flags |= (ExceptionSetFlags.OverflowException | ExceptionSetFlags.DivideByZeroException);
                    }
                    else if (intrinsicId is NI_X86Base_DivRem or NI_X86Base_X64_DivRem)
                    {
                        flags |= (ExceptionSetFlags.OverflowException | ExceptionSetFlags.DivideByZeroException);
                    }
                }

                return flags;
            }

            default:
            {
                assert(!_oper.MayOverflow && !_oper.IsIndirOrArrMetaData);
                return ExceptionSetFlags.None;
            }
        }
    }

    private GenTreeFlags GetLastUseBit(int fieldIndex)
    {
        assert(fieldIndex < 4);
        assert(_oper.IsAnyLocal || _oper.IsCopyOrReload);
        return (GenTreeFlags)(1 << (FIELD_LAST_USE_SHIFT + fieldIndex));
    }

    /// <summary>Get the struct layout for this node.</summary>
    /// <param name="compiler">The Compiler instance</param>
    /// <returns>The struct layout of this node; it must have one.</returns>
    /// <remarks>This is the "general" method for getting the layout, the more efficient node-specific ones should be used in case the node's oper is known.</remarks>
    public unsafe ClassLayout GetLayout(Compiler compiler)
    {
        assert(varTypeIsStruct(_type));
        var structHnd = NO_CLASS_HANDLE;

        switch (_oper)
        {
            case GT_LCL_VAR:
            case GT_STORE_LCL_VAR:
            {
                var layout = compiler.lvaGetDesc(AsLclVar().LclNum).Layout;
                assert(layout is not null);
                return layout;
            }

            case GT_LCL_FLD:
            case GT_STORE_LCL_FLD:
            {
                var layout = AsLclFld().Layout;
                assert(layout is not null);
                return layout;
            }

            case GT_BLK:
            case GT_STORE_BLK:
            {
                return AsBlk().Layout;
            }

            case GT_COMMA:
            {
                return AsOp().Op2.GetLayout(compiler);
            }

            case GT_HWINTRINSIC when Configuration.FEATURE_HW_INTRINSICS:
            {
                return AsHWIntrinsic().GetLayout(compiler);
            }

            case GT_CALL:
            {
                structHnd = AsCall().RetClsHnd;
                break;
            }

            case GT_RET_EXPR:
            {
                structHnd = AsRetExpr().InlineCandidate.AsCall().RetClsHnd;
                break;
            }

            default:
            {
                unreached();
                break;
            }
        }
        return compiler.typGetObjLayout(structHnd);
    }

    /// <summary>Return the register count for a multi-reg node.</summary>
    /// <param name="comp">Compiler instance. Required for MultiRegLclVar, unused otherwise.</param>
    /// <returns>Returns the number of registers defined by this node.</returns>
    public byte GetMultiRegCount(Compiler comp)
    {
        if (Configuration.FEATURE_MULTIREG_RET)
        {
            if (IsMultiRegCall)
            {
                return AsCall().ReturnTypeDesc.ReturnRegCount;
            }

            if (Configuration.TARGET_32BIT && _oper.IsMultiRegOp)
            {
                return AsMultiRegOp().RegCount;
            }
        }

        if (_oper.IsCopyOrReload)
        {
            return AsCopyOrReload().RegCount;
        }

        if (Configuration.FEATURE_HW_INTRINSICS && _oper.IsHWIntrinsic)
        {
            return HWIntrinsicInfo.GetMultiRegCount(AsHWIntrinsic().HWIntrinsicId);
        }

        if (IsMultiRegStoreLclVar)
        {
            assert(comp is not null);
            return AsLclVar().GetFieldCount(comp);
        }

        NO_WAY("GetMultiRegCount called with non-multireg node");
        return 1;
    }

    /// <summary>Get a specific register, based on regIndex, that is produced by this node.</summary>
    /// <param name="regIndex">which register to return (must be 0 for non-multireg nodes)</param>
    /// <returns>The register, if any, assigned to this index for this node.</returns>
    /// <remarks>All targets that support multi-reg ops of any kind also support multi-reg return values for calls. Should that change with a future target, this method will need to change accordingly.</remarks>
    public regNumber GetRegByIndex(byte regIndex)
    {
        assert(_oper is not GT_STORE_LCL_VARS);

        if (regIndex is 0)
        {
            return RegNum;
        }

        if (Configuration.FEATURE_MULTIREG_RET)
        {
            if (IsMultiRegCall)
            {
                return AsCall().GetRegNumByIdx(regIndex);
            }

            if (Configuration.TARGET_32BIT && _oper.IsMultiRegOp)
            {
                return AsMultiRegOp().GetRegNumByIdx(regIndex);
            }
        }

        if (_oper.IsCopyOrReload)
        {
            return AsCopyOrReload().GetRegNumByIdx(regIndex);
        }

        if (Configuration.FEATURE_HW_INTRINSICS && _oper.IsHWIntrinsic)
        {
            return AsHWIntrinsic().GetRegNumByIdx(regIndex);
        }

        if (_oper.IsScalarLocal)
        {
            return AsLclVar().GetRegNumByIdx(regIndex);
        }

        NO_WAY("Invalid regIndex for GetRegFromMultiRegNode");
        return REG_NA;
    }

    /// <summary>Get the first matching use edge for an operand of this tree.</summary>
    /// <param name="def">the node to find the use for</param>
    /// <returns>On success, the use edge for <paramref name="def" />, in which case it can be used to replace <paramref name="def" /> with another node; otherwise a <c>null</c> reference.</returns>
#nullable disable
    public ref GenTree GetUseRefOrNullRef(GenTree def)
    {
        ref var use = ref Unsafe.NullRef<GenTree>();
        var oper = _oper;

        if (!oper.IsLeaf)
        {
            if (oper.IsSpecial)
            {
                switch (_oper)
                {
                    case GT_PHI:
                    {
                        foreach (var phiUse in AsPhi().Uses)
                        {
                            if (def == phiUse.Node)
                            {
                                use = ref phiUse.NodeRef;
                                break;
                            }
                        }
                        break;
                    }

                    case GT_CMPXCHG:
                    {
                        var cmpXchgNode = AsCmpXchg();

                        if (def == cmpXchgNode.Addr)
                        {
                            use = ref cmpXchgNode.AddrRef;
                        }
                        else if (def == cmpXchgNode.Data)
                        {
                            use = ref cmpXchgNode.DataRef;
                        }
                        else if (def == cmpXchgNode.Comparand)
                        {
                            use = ref cmpXchgNode.ComparandRef;
                        }
                        break;
                    }

                    case GT_SELECT:
                    case GT_SELECT_NEG:
                    case GT_SELECT_INV:
                    case GT_SELECT_INC:
                    {
                        var conditionalNode = AsConditional();

                        if (def == conditionalNode.Cond)
                        {
                            use = ref conditionalNode.CondRef;
                        }
                        else if (def == conditionalNode.Op1)
                        {
                            use = ref conditionalNode.Op1Ref;
                        }
                        else if (def == conditionalNode.Op2)
                        {
                            use = ref conditionalNode.Op2Ref;
                        }
                        break;
                    }

                    case GT_WASM_SELECT:
                    {
                        var conditionalNode = AsConditional();

                        if (def == conditionalNode.Op1)
                        {
                            use = ref conditionalNode.Op1Ref;
                        }
                        else if (def == conditionalNode.Op2)
                        {
                            use = ref conditionalNode.Op2Ref;
                        }
                        else if (def == conditionalNode.Cond)
                        {
                            use = ref conditionalNode.CondRef;
                        }
                        break;
                    }

                    case GT_HWINTRINSIC when Configuration.FEATURE_HW_INTRINSICS:
                    {
                        foreach (ref var multiOpUse in AsMultiOp().Operands)
                        {
                            if (def == multiOpUse)
                            {
                                use = ref multiOpUse;
                                break;
                            }
                        }
                        break;
                    }

                    case GT_ARR_ELEM:
                    {
                        var arrElemNode = AsArrElem();

                        if (def == arrElemNode.ArrObj)
                        {
                            use = ref arrElemNode.ArrObjRef;
                        }
                        else
                        {
                            var arrInds = arrElemNode.ArrInds;

                            foreach (ref var arrInd in arrInds[..arrElemNode.ArrRank])
                            {
                                if (def == arrInd)
                                {
                                    use = ref arrInd;
                                    break;
                                }
                            }
                        }
                        break;
                    }

                    case GT_CALL:
                    {
                        var callNode = AsCall();

                        if (def == callNode.ControlExpr)
                        {
                            use = ref callNode.ControlExprRef;
                        }
                        else
                        {
                            foreach (var arg in callNode.Args.Args)
                            {
                                if (def == arg.EarlyNode)
                                {
                                    use = ref arg.EarlyNodeRef;
                                    break;
                                }
                                else if (def == arg.LateNode)
                                {
                                    use = ref arg.LateNodeRef;
                                    break;
                                }
                            }
                        }
                        break;
                    }

                    case GT_FIELD_LIST:
                    {
                        foreach (var fieldListUse in AsFieldList().Uses)
                        {
                            if (def == fieldListUse.Node)
                            {
                                use = ref fieldListUse.NodeRef;
                                break;
                            }
                        }
                        break;
                    }

                    default:
                    {
                        unreached();
                        break;
                    }
                }
            }
            else
            {
                assert(oper.IsUnary || oper.IsBinary);
                var opNode = AsUnOp();

                if (def == opNode.Op1)
                {
                    use = ref opNode.Op1Ref;
                }
                else if (_oper.IsBinary && (def == AsOp().Op2))
                {
                    use = ref AsOp().Op2Ref;
                }
            }
        }
        return ref use;
    }
#nullable restore

    public static string gtGetHandleKindString(GenTreeFlags flags)
    {
        var handleKind = flags & GTF_ICON_HDL_MASK;
        return handleKind switch {
            0 => "",
            GTF_ICON_SCOPE_HDL => nameof(GTF_ICON_SCOPE_HDL),
            GTF_ICON_CLASS_HDL => nameof(GTF_ICON_CLASS_HDL),
            GTF_ICON_METHOD_HDL => nameof(GTF_ICON_METHOD_HDL),
            GTF_ICON_FIELD_HDL => nameof(GTF_ICON_FIELD_HDL),
            GTF_ICON_STATIC_HDL => nameof(GTF_ICON_STATIC_HDL),
            GTF_ICON_STR_HDL => nameof(GTF_ICON_STR_HDL),
            GTF_ICON_OBJ_HDL => nameof(GTF_ICON_OBJ_HDL),
            GTF_ICON_CONST_PTR => nameof(GTF_ICON_CONST_PTR),
            GTF_ICON_GLOBAL_PTR => nameof(GTF_ICON_GLOBAL_PTR),
            GTF_ICON_VARG_HDL => nameof(GTF_ICON_VARG_HDL),
            GTF_ICON_TOKEN_HDL => nameof(GTF_ICON_TOKEN_HDL),
            GTF_ICON_TLS_HDL => nameof(GTF_ICON_TLS_HDL),
            GTF_ICON_FTN_ADDR => nameof(GTF_ICON_FTN_ADDR),
            GTF_ICON_BBC_PTR => nameof(GTF_ICON_BBC_PTR),
            GTF_ICON_STATIC_BOX_PTR => nameof(GTF_ICON_STATIC_BOX_PTR),
            GTF_ICON_FIELD_SEQ => nameof(GTF_ICON_FIELD_SEQ),
            GTF_ICON_STATIC_ADDR_PTR => nameof(GTF_ICON_STATIC_ADDR_PTR),
            GTF_ICON_SECREL_OFFSET => nameof(GTF_ICON_SECREL_OFFSET),
            GTF_ICON_TLSGD_OFFSET => nameof(GTF_ICON_TLSGD_OFFSET),
            _ => "ILLEGAL!",
        };
    }

    /// <summary>Returns true if the data pointed to by a handle address is guaranteed to be invariant.</summary>
    /// <param name="flags">the handle kind</param>
    /// <returns></returns>
    public static bool HandleKindDataIsInvariant(GenTreeFlags flags)
    {
        var handleKindIndex = HandleKindToHandleKindIndex(flags);
        return (s_handleKindFlags[handleKindIndex] & HKF_INVARIANT) is not 0;
    }

    /// <summary>Returns true if the data pointed to by a handle address is guaranteed to be non-null if interpreted as a pointer.</summary>
    /// <param name="flags">the handle kind</param>
    /// <returns></returns>
    public static bool HandleKindDataIsNotNull(GenTreeFlags flags)
    {
        var handleKindIndex = HandleKindToHandleKindIndex(flags);
        return (s_handleKindFlags[handleKindIndex] & HKF_NONNULL) is not 0;
    }

    public static int HandleKindToHandleKindIndex(GenTreeFlags kind)
    {
        assert((kind & GTF_ICON_HDL_MASK) != 0);
        var index = ((int)(kind) >> HANDLE_KIND_INDEX_SHIFT) - 1;

        assert(index < (int)(HandleKindIndex.COUNT));
        return index;
    }

    /// <summary>Whether node been assigned a register by LSRA</summary>
    /// <param name="compiler">Compiler instance. Required for multi-reg lcl var; ignored otherwise.</param>
    /// <returns>Returns true if the node was assigned a register.</returns>
    /// <remarks>
    ///   <para>In case of multi-reg call nodes, it is considered having a reg if regs are allocated for ALL its return values.</para>
    ///   <para>REVIEW: why is this ALL and the other cases are ANY? Explain.</para>
    ///   <para>In case of GT_COPY or GT_RELOAD of a multi-reg call, GT_COPY/GT_RELOAD is considered having a reg if it has a reg assigned to ANY of its positions.</para>
    ///   <para>In case of multi-reg local vars, it is considered having a reg if it has a reg assigned for ANY of its positions.</para>
    /// </remarks>
    public bool HasReg(Compiler? compiler)
    {
        var result = false;

        if (IsMultiRegCall)
        {
            var call = AsCall();
            var regCount = call.ReturnTypeDesc.ReturnRegCount;

            // A Multi-reg call node is said to have regs, if it has reg assigned to each of its result registers.
            for (byte i = 0; i < regCount; i++)
            {
                result = (call.GetRegNumByIdx(i) != REG_NA);

                if (!result)
                {
                    break;
                }
            }
        }
        else if (IsCopyOrReloadOfMultiRegCall)
        {
            var copyOrReload = AsCopyOrReload();
            var call = copyOrReload.Op1.AsCall();

            var regCount = call.ReturnTypeDesc.ReturnRegCount;

            // A Multi-reg copy or reload node is said to have regs, if it has valid regs in any of the positions.
            for (byte i = 0; i < regCount; i++)
            {
                result = (copyOrReload.GetRegNumByIdx(i) != REG_NA);

                if (result)
                {
                    break;
                }
            }
        }
        else if (IsMultiRegStoreLclVar)
        {
            assert(compiler is not null);

            var lclNode = AsLclVar();
            var regCount = lclNode.GetFieldCount(compiler);

            // A Multi-reg local vars is said to have regs, if it has valid regs in any of the positions.
            for (byte i = 0; i < regCount; i++)
            {
                result = (lclNode.GetRegNumByIdx(i) != REG_NA);

                if (result)
                {
                    break;
                }
            }
        }
        else
        {
            result = (RegNum != REG_NA);
        }
        return result;
    }

    /// <summary>May this indirection-like node throw an NRE?</summary>
    /// <param name="compiler">the compiler instance</param>
    /// <returns>Whether this node's address may be null.</returns>
    public bool IndirMayFault(Compiler compiler)
    {
        assert(_oper.IsIndirOrArrMetaData);
        return ((_flags & GTF_IND_NONFAULTING) == 0) && compiler.fgAddrCouldBeNull(IndirOrArrMetaDataAddr);
    }

    public bool IsHWIntrinsic(NamedIntrinsic intrinsicId) =>
        Configuration.FEATURE_HW_INTRINSICS && _oper.IsHWIntrinsic && (AsHWIntrinsic().HWIntrinsicId == intrinsicId);

    public GenTree? GetOp2IfPresent()
    {
        var op2 = _oper.IsBinary ? AsOp().Op2 : null;
        if (Configuration.DEBUG)
        {
            assert((op2 is not null) || !RequiresNonNullOp2(_oper));
        }

        return op2;
    }

    private static bool RequiresNonNullOp2(genTreeOps oper)
    {
        return oper switch {
            GT_ADD or GT_SUB or GT_MUL or GT_DIV or GT_MOD or GT_UDIV or GT_UMOD or
            GT_OR or GT_XOR or GT_AND or GT_LSH or GT_RSH or GT_RSZ or GT_ROL or GT_ROR or
            GT_EQ or GT_NE or GT_LT or GT_LE or GT_GE or GT_GT or GT_COMMA or GT_QMARK or
            GT_COLON or GT_INDEX_ADDR => true,
            _ => false,
        };
    }

    public bool IsConvertMaskToVector =>
        (Configuration.TARGET_XARCH && IsHWIntrinsic(NI_AVX512_ConvertMaskToVector)) ||
        (Configuration.TARGET_ARM64 && IsHWIntrinsic(NI_Sve_ConvertMaskToVector));

    public bool IsConvertVectorToMask =>
        (Configuration.TARGET_XARCH && IsHWIntrinsic(NI_AVX512_ConvertVectorToMask)) ||
        (Configuration.TARGET_ARM64 && IsHWIntrinsic(NI_Sve_ConvertVectorToMask));

    public bool CanBeSveMask =>
        Configuration.TARGET_ARM64 && Configuration.FEATURE_MASKED_HW_INTRINSICS &&
        (IsConvertMaskToVector || varTypeIsMask(Type) || IsVectorZero);

    public bool IsIconHandle() => _oper.IsCnsIntOrI && AsIntCon().IsIconHandle();

    public bool IsIconHandle(GenTreeFlags handleType)
        => _oper.IsCnsIntOrI && AsIntCon().IsIconHandle(handleType);

    public bool IsTlsIconHandle()
    {
        if (IsIconHandle())
        {
            const GenTreeFlags tlsFlags = GTF_ICON_TLSGD_OFFSET | GTF_ICON_TLS_HDL;
            return (Flags & tlsFlags) == tlsFlags;
        }

        return false;
    }

    public bool IsNotGcDef()
    {
        if (IsIntegralConst(0) || Oper is GT_LCL_ADDR or GT_LCLHEAP)
        {
            return true;
        }

        if ((_oper.IsCnsIntOrI && AsIntCon().IsIconHandle(GTF_ICON_OBJ_HDL))
            || ((Oper is GT_ADD) && AsOp().Op1.Oper.IsCnsIntOrI
                && AsOp().Op1.AsIntCon().IsIconHandle(GTF_ICON_OBJ_HDL)))
        {
            return true;
        }

        return false;
    }

    public bool IsIntegralConst(long value) => _oper.IsIntegralConst && AsIntConCommon().IsIntegralConst(value);

    public bool IsLastUse(int fieldIndex)
    {
        if (_oper is GT_STORE_LCL_VARS)
        {
            return (AsStoreLclVars().GetDestination(fieldIndex).Flags & GTF_VAR_DEATH) != 0;
        }
        assert(_oper.IsAnyLocal || _oper.IsCopyOrReload);
        return (_flags & GetLastUseBit(fieldIndex)) is not 0;
    }

    public bool IsNeverNegative(Compiler comp)
    {
        assert(varTypeIsIntegral(_type));

        if (_oper.IsIntegralConst)
        {
            return !AsIntConCommon().ImmedValNeedsReloc(comp) && (AsIntConCommon().IntegralValue >= 0);
        }

        if (_oper is GT_LCL_VAR)
        {
            if (AsLclVar().IsNeverNegative(comp))
            {
                // This is an early exit, it doesn't cover all cases
                return true;
            }
        }

        if (IntegralRange.ForNode(this, comp).IsNonNegative)
        {
            return true;
        }

        if ((comp.vnStore is not null) && comp.vnStore.IsVNNeverNegative(_vnPair.Conservative))
        {
            return true;
        }

        return false;
    }

    public bool IsNeverNegativeOne(Compiler comp)
    {
        assert(varTypeIsIntegral(_type));
        var result = false;

        if (IsNeverNegative(comp))
        {
            result = true;
        }
        else if (_oper.IsIntegralConst)
        {
            result = !AsIntConCommon().IsIntegralConst(-1);
        }
        return result;
    }

    public bool IsNeverZero()
    {
        assert(varTypeIsIntegral(_type));
        var result = false;

        if (_oper.IsIntegralConst)
        {
            result = !AsIntConCommon().IsIntegralConst(0);
        }
        return result;
    }

    public bool IsTrueMask(var_types simdBaseType) => _oper.IsCnsMsk && AsMskCon().IsTrue(simdBaseType);

    public bool IsVectorBroadcast(var_types simdBaseType)
        => Configuration.FEATURE_SIMD && _oper.IsCnsVec && AsVecCon().IsBroadcast(simdBaseType);

    public bool IsVectorPerElementMask(Compiler compiler, var_types simdBaseType, byte simdSize)
    {
        if (!Configuration.FEATURE_SIMD)
        {
            return false;
        }

        if (!Configuration.FEATURE_HW_INTRINSICS)
        {
            return false;
        }

        // Keep in sync with ValueNumStore.IsVectorPerElementMask.
        var elementCount = GenTreeVecCon.ElementCount(simdSize, simdBaseType);
        if (!varTypeIsSimd(Type) || (Type.Size != simdSize))
        {
            return false;
        }

        if (_oper.IsCnsVec)
        {
            return ElementsAreAllBitsSetOrZero(AsVecCon().SimdVal.AsSpan<byte>(), simdBaseType, elementCount);
        }

        if (_oper == GT_LCL_VAR)
        {
            return compiler.lvaGetDesc(AsLclVar().LclNum).IsVectorPerElementMask(simdBaseType);
        }

        if (!_oper.IsHWIntrinsic)
        {
            return false;
        }

        var intrinsic = AsHWIntrinsic();
        var intrinsicId = intrinsic.HWIntrinsicId;
        if (intrinsic.SimdSize != simdSize)
        {
            return false;
        }

        if (HWIntrinsicInfo.ReturnsPerElementMask(intrinsicId))
        {
            // A ushort mask also forms byte masks, but two byte masks can form 0x00FF,
            // which is not a ushort mask. Only larger-to-smaller lane widths are safe.
            return intrinsic.SimdBaseType.Size >= simdBaseType.Size;
        }

        var oper = GenTreeHWIntrinsic.GetOperForHWIntrinsicId(intrinsicId, simdBaseType, out var isScalar);
        // Some AdvSimd comparisons still lack the ReturnsPerElementMask annotation.
        if (Configuration.TARGET_ARM64 && !isScalar && (oper is GT_EQ or GT_NE or GT_GT or GT_GE or GT_LT or GT_LE))
        {
            return intrinsic.SimdBaseType.Size >= simdBaseType.Size;
        }

        switch (oper)
        {
            case GT_AND:
            case GT_AND_NOT:
            case GT_OR:
            case GT_OR_NOT:
            case GT_XOR:
            case GT_XOR_NOT:
            {
                return intrinsic.GetOp(1).IsVectorPerElementMask(compiler, simdBaseType, simdSize) &&
                    intrinsic.GetOp(2).IsVectorPerElementMask(compiler, simdBaseType, simdSize);
            }

            case GT_NOT:
            {
                return intrinsic.GetOp(1).IsVectorPerElementMask(compiler, simdBaseType, simdSize);
            }

            default:
            {
                assert(!GenTreeHWIntrinsic.OperIsBitwiseHWIntrinsic(oper));
                break;
            }
        }
        return false;
    }

    public bool IsVectorNaN(var_types simdBaseType)
        => Configuration.FEATURE_SIMD && _oper.IsCnsVec && AsVecCon().IsNaN(simdBaseType);

    public bool IsVectorNegativeZero(var_types simdBaseType)
        => Configuration.FEATURE_SIMD && _oper.IsCnsVec && AsVecCon().IsNegativeZero(simdBaseType);

    /// <summary>Check whether the operation may throw.</summary>
    /// <param name="comp">Compiler instance</param>
    /// <returns>True if the given operator may cause an exception</returns>
    public bool MayThrow(Compiler comp)
        => Exceptions(comp) != ExceptionSetFlags.None;

    public bool Precedes(GenTree other)
    {
        assert(other is not null);

        for (var node = _next; node is not null; node = node._next)
        {
            if (node == other)
            {
                return true;
            }
        }
        return false;
    }

    private const int BASH_HASH_SIZE = 211;

    private static class MeasurementData
    {
        internal static class NodeBashing
        {
            internal static readonly BashHashDsc[] s_bashHash = Configuration.NODEBASH_STATS
                ? new BashHashDsc[BASH_HASH_SIZE]
                : [];
        }

        internal static class OperatorCounts
        {
            private static readonly uint[] s_counts = Configuration.COUNT_AST_OPERS
                ? new uint[(int)GT_COUNT + 1]
                : [];

            internal static ref uint GetCount(uint op)
            {
                return ref s_counts[(int)op];
            }
        }
    }

    private static int hashme(genTreeOps op1, genTreeOps op2)
    {
        return (((int)(op1) * 104729) ^ ((int)(op2) * 56569)) % BASH_HASH_SIZE;
    }

    private void RecordOperBashing(genTreeOps operOld, genTreeOps operNew)
    {
        var hash = hashme(operOld, operNew);
        ref var desc = ref MeasurementData.NodeBashing.s_bashHash[hash];

        if (desc.bhFullHash != hash)
        {
            noway_assert(desc.bhCount is 0); // if this ever fires, need fix the hash fn
            desc.bhFullHash = hash;
        }

        desc.bhCount += 1;
        desc.bhOperOld = operOld;
        desc.bhOperNew = operNew;
    }

    /// <summary>Replace a given operand to this node with a new operand.</summary>
    /// <param name="useEdge">the use edge that points to the operand to be replaced.</param>
    /// <param name="replacement">the replacement node.</param>
    /// <remarks>If the current node is a call node, this will also update the call argument table if necessary.</remarks>
    public void ReplaceOperand(ref GenTree useEdge, GenTree replacement)
    {
        assert(Unsafe.AreSame(in GetUseRefOrNullRef(useEdge), in useEdge));
        useEdge = replacement;
    }

    /// <summary>Check whether the operation requires GTF_CALL flag regardless of the children's flags.</summary>
    /// <param name="comp"></param>
    /// <returns></returns>
    public bool RequiresCallFlag(Compiler comp) => _oper switch {
        GT_ASYNC_CONTINUATION => true,
        GT_GCPOLL => true,
        GT_INTRINSIC => comp.IsIntrinsicImplementedByUserCall(AsIntrinsic().IntrinsicName),
        GT_KEEPALIVE => true,
        GT_LCLHEAP => true,
        GT_NONLOCAL_JMP => true,
        GT_HWINTRINSIC => Configuration.FEATURE_HW_INTRINSICS && AsHWIntrinsic().RequiresCallFlag(),
        GT_CALL => true,
        GT_RETURN_SUSPEND => true,
        GT_PATCHPOINT => true,
        GT_PATCHPOINT_FORCED => true,
        GT_SWIFT_ERROR => Configuration.SWIFT_SUPPORT,
        // Variable shifts of a long end up being helper calls, so mark the tree as such in morph.
        // This is potentially too conservative, since they'll get treated as having side effects.
        // It is important to mark them as calls so if they are part of an argument list,
        // they will get sorted and processed properly (for example, it is important to handle
        // all nested calls before putting struct arguments in the argument registers). We
        // could mark the trees just before argument processing, but it would require a full
        // tree walk of the argument tree, so we just do it when morphing, instead, even though we'll
        // mark non-argument trees (that will still get converted to calls, anyway).
        GT_LSH when Configuration.FEATURE_FIXED_OUT_ARGS && Configuration.TARGET_32BIT =>
            Type is TYP_LONG && (AsOp().Op2.Oper is not GT_CNS_INT),
        GT_RSH when Configuration.FEATURE_FIXED_OUT_ARGS && Configuration.TARGET_32BIT =>
            Type is TYP_LONG && (AsOp().Op2.Oper is not GT_CNS_INT),
        GT_RSZ when Configuration.FEATURE_FIXED_OUT_ARGS && Configuration.TARGET_32BIT =>
            Type is TYP_LONG && (AsOp().Op2.Oper is not GT_CNS_INT),
        _ => false,
    };

    public void SetAllEffectsFlags(GenTree source)
        => SetAllEffectsFlags(source._flags & GTF_ALL_EFFECT);

    public void SetAllEffectsFlags(GenTree source1, GenTree source2)
        => SetAllEffectsFlags((source1._flags | source2._flags) & GTF_ALL_EFFECT);

    public void SetAllEffectsFlags(GenTreeFlags sourceFlags)
    {
        assert((sourceFlags & ~GTF_ALL_EFFECT) == 0);
        _flags = (_flags & ~GTF_ALL_EFFECT) | sourceFlags;
    }

    // Set the costs. They are always both set at the same time.
    // Don't use the "put" property: force calling this function, to make it more obvious in the few places that set the values.
    // Note that costs are only set in gtSetEvalOrder() and its callees.
    public void SetCosts(uint costEx, uint costSz)
    {
        assert(costEx != uint.MaxValue);
        assert(costSz != uint.MaxValue);

        if (Configuration.DEBUG)
        {
            _costsInitialized = true;
        }

        _costEx = (byte)uint.Min(costEx, MAX_COST);
        _costSz = (byte)uint.Min(costSz, MAX_COST);
    }

    /// <summary>Set GTF_EXCEPT and GTF_IND_NONFAULTING flags as appropriate on an indirection or an array length node.</summary>
    /// <param name="compiler"></param>
    public void SetIndirExceptionFlags(Compiler compiler)
    {
        assert(_oper.IsIndirOrArrMetaData && (_oper.IsSimple || (_oper is GT_CMPXCHG)));

        if (IndirMayFault(compiler))
        {
            _flags |= GTF_EXCEPT;
        }
        else
        {
            var addr = IndirOrArrMetaDataAddr;

            _flags |= GTF_IND_NONFAULTING;
            _flags &= ~GTF_EXCEPT;
            _flags |= (addr._flags & GTF_EXCEPT);

            if (_oper.IsBinary)
            {
                _flags |= AsOp().Op2._flags & GTF_EXCEPT;
            }
            else if (Oper is GT_CMPXCHG)
            {
                var cmpXchg = AsCmpXchg();

                _flags |= cmpXchg.Data._flags & GTF_EXCEPT;
                _flags |= cmpXchg.Comparand._flags & GTF_EXCEPT;
            }
        }
    }

    public void SetLastUse(int fieldIndex, bool value)
    {
        if (_oper is GT_STORE_LCL_VARS)
        {
            ref var destination = ref AsStoreLclVars().GetDestination(fieldIndex);
            destination.Flags = (destination.Flags & ~GTF_VAR_DEATH) | (value ? GTF_VAR_DEATH : 0);
            return;
        }
        assert(_oper.IsAnyLocal || _oper.IsCopyOrReload);
        var lastUseBit = GetLastUseBit(fieldIndex);
        _flags = (_flags & ~lastUseBit) | (value ? lastUseBit : 0);
    }

    /// <summary>Return a zero constant with this node's logical identity. The caller must replace its owning use.</summary>
    internal GenTree BashToZeroConst(var_types type, NodeThreading threading = NodeThreading.None)
    {
        GenTree result;

        if (varTypeIsFloating(type))
        {
            result = new GenTreeDblCon(type, 0.0, this, threading);
        }
        else
        {
            assert(varTypeIsIntegral(type) || varTypeIsGC(type));
            type = type.ActualType;
            result = Configuration.TARGET_64BIT || (type is not TYP_LONG)
                ? new GenTreeIntCon(type, 0, fields: null, this, threading)
                : new GenTreeLngCon(0, this, threading);
        }

        result._vnPair.SetBoth(ValueNumStore.NoVN);
        return result;
    }

    internal virtual GenTree CloneForMorphStress(Compiler compiler)
    {
        if (!Configuration.DEBUG)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.MorphStressCloningIsOnlyAvailableInDebugBuilds);
        }

        assert((_prev is null) && (_next is null));
        var clone = (GenTree)MemberwiseClone();
        clone.CopyDebugDataFrom(this, copyDerivedDebugData: true);
        clone._seqNum = 0;

        // Native allocates a destination before ReplaceWith restores the source ID.
        JitTls.IncrementCompGenTreeID(compiler);
        return clone;
    }

    public void BashToNOP()
    {
        // GT_NOP uses only base fields, so retain the managed object and its logical node identity.
        SetOperRaw(GT_NOP);
        _vnPair.SetBoth(ValueNumStore.NoVN);
        _type = TYP_VOID;
        _flags &= GTF_COMMON_MASK & ~(GTF_ALL_EFFECT | GTF_REVERSE_OPS);
    }

    public void SetOper(genTreeOps oper, ValueNumberUpdate vnUpdate = CLEAR_VN)
    {
        if (Configuration.HOST_64BIT && !Configuration.TARGET_64BIT &&
            (Oper is GT_CNS_LNG) && (oper is GT_CNS_INT))
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.ReplaceALongConstantAtItsOwningUseRatherThanChangingItsManagedRuntimeType);
        }

        assert(oper.StructType == GetType());

        // Make sure the node isn't too small for the new operator
        SetOperRaw(oper);

        if (vnUpdate is CLEAR_VN)
        {
            // Clear the ValueNum field as well.
            _vnPair.SetBoth(ValueNumStore.NoVN);
        }

        if (Configuration.DEBUG && oper.IsUnary && (this is GenTreeOp op))
        {
            op.Op2Ref = null;
        }

        switch (oper)
        {
            case GT_CNS_INT:
                AsIntCon().FieldSeq = null;
                AsIntCon().ResetTargetHandle();
                break;
            case GT_LCL_FLD:
            case GT_STORE_LCL_FLD:
                AsLclFld().LclOffs = 0;
                AsLclFld().Layout = null;
                break;
            case GT_LCL_ADDR:
                AsLclFld().Layout = null;
                break;
            case GT_CALL:
                AsCall().Args = default;
                break;
            case GT_LCL_VAR:
            case GT_STORE_LCL_VAR:
                AsLclVar().ResetLclILOffs();
                break;
        }
    }

    private void SetOperRaw(genTreeOps oper)
    {
        // Please do not do anything here other than assign to _oper (debug-only code is OK, but should be kept to a minimum).

        // nop unless NODEBASH_STATS is enabled
        if (Configuration.NODEBASH_STATS)
        {
            RecordOperBashing(_oper, oper);
        }

        // Bashing to MultiOp nodes is currently not supported.
        assert(!oper.IsMultiOp);

        _oper = oper;
    }

    // Visits each operand of this node. The operand must be either a lambda, function, or functor with the signature
    // `GenTree::VisitResult VisitorFunction(GenTree* operand)`. Here is a simple example:
    //
    //     unsigned operandCount = 0;
    //     node->VisitOperands([&](GenTree* operand) -> GenTree::VisitResult)
    //     {
    //         operandCount++;
    //         return GenTree::VisitResult::Continue;
    //     });
    //
    // This function is generally more efficient that the operand iterator and should be preferred over that API for
    // hot code, as it affords better opportunities for inlining and achieves shorter dynamic path lengths when
    // deciding how operands need to be accessed.
    //
    // Note that this function does not respect `GTF_REVERSE_OPS`. This is always safe in LIR, but may be dangerous
    // in HIR if for some reason you need to visit operands in the order in which they will execute.
    public VisitResult VisitOperands(GenTreeVisitorFunc visitor)
    {
        var adapter = new DelegateOperandVisitor(visitor);
        return VisitOperandUses(ref adapter);
    }

    public VisitResult VisitOperands<TVisitor>(ref TVisitor visitor)
        where TVisitor : struct, IGenTreeOperandVisitor<TVisitor>
    {
        var adapter = new NonMutatingOperandAdapter<TVisitor>(ref visitor);
        return VisitOperandUses(ref adapter);
    }

    private readonly struct DelegateOperandVisitor : IGenTreeOperandUseVisitor<DelegateOperandVisitor>
    {
        private readonly GenTreeVisitorFunc _visitor;

        public DelegateOperandVisitor(GenTreeVisitorFunc visitor)
        {
            _visitor = visitor;
        }

        public VisitResult Visit(ref GenTree use) => _visitor(use);
    }

    private ref struct NonMutatingOperandAdapter<TVisitor> : IGenTreeOperandUseVisitor<NonMutatingOperandAdapter<TVisitor>>
        where TVisitor : struct, IGenTreeOperandVisitor<TVisitor>
    {
        private ref TVisitor _visitor;

        public NonMutatingOperandAdapter(ref TVisitor visitor)
        {
            _visitor = ref visitor;
        }

        public VisitResult Visit(ref GenTree use) => _visitor.Visit(use);
    }

    private struct FirstOperandVisitor : IGenTreeOperandVisitor<FirstOperandVisitor>
    {
        public GenTree? Operand;

        public VisitResult Visit(GenTree operand)
        {
            Operand = operand;
            return VisitResult.Abort;
        }
    }

    public GenTree FirstNodeInOperandOrder()
    {
        var node = this;
        VisitResult visitResult;

        do
        {
            var visitor = new FirstOperandVisitor();
            visitResult = node.VisitOperands(ref visitor);

            if (visitResult is VisitResult.Abort)
            {
                node = visitor.Operand!;
            }
        } while (visitResult is VisitResult.Abort);

        return node;
    }

    public VisitResult VisitOperandUses(GenTreeUseVisitorFunc visitor)
    {
        var adapter = new DelegateOperandUseVisitor(visitor);
        return VisitOperandUses(ref adapter);
    }

    public VisitResult VisitOperandUses<TVisitor>(ref TVisitor visitor)
        where TVisitor : IGenTreeOperandUseVisitor<TVisitor>, allows ref struct
    {
        var result = VisitResult.Continue;
        var oper = _oper;

        if (oper.IsLeaf)
        {
            // Nothing to handle
        }
        else if (oper.IsBinary)
        {
            var op = AsOp();

            if (op.Op1 is not null)
            {
                result = visitor.Visit(ref op.Op1Ref);
            }
            else
            {
                if (Configuration.DEBUG)
                {
                    assert(op.IsNullOp1Legal);
                }
            }

            // We can have null op1 and non-null op2 for some nodes, such as GT_LEA

            if (result is not VisitResult.Abort)
            {
                if (op.Op2 is not null)
                {
                    result = visitor.Visit(ref op.Op2Ref);
                }
                else if (Configuration.DEBUG)
                {
                    assert(op.IsNullOp2Legal);
                }
            }
        }
        else if (oper.IsUnary)
        {
            var unOp = AsUnOp();

            if (unOp.Op1 is not null)
            {
                result = visitor.Visit(ref unOp.Op1Ref);
            }
            else
            {
                if (Configuration.DEBUG)
                {
                    assert(unOp.IsNullOp1Legal);
                }
            }
        }
        else
        {
            assert(oper.IsSpecial);

            switch (oper)
            {
                case GT_PHI:
                {
                    var phi = AsPhi();

                    foreach (var use in phi.Uses)
                    {
                        result = visitor.Visit(ref use.NodeRef);

                        if (result is VisitResult.Abort)
                        {
                            break;
                        }
                    }
                    break;
                }

                case GT_CMPXCHG:
                {
                    var cmpXchg = AsCmpXchg();
                    result = visitor.Visit(ref cmpXchg.AddrRef);

                    if (result is not VisitResult.Abort)
                    {
                        result = visitor.Visit(ref cmpXchg.DataRef);

                        if (result is not VisitResult.Abort)
                        {
                            result = visitor.Visit(ref cmpXchg.ComparandRef);
                        }
                    }
                    break;
                }

                case GT_SELECT_NEG:
                case GT_SELECT_INV:
                case GT_SELECT_INC:
                case GT_SELECT:
                {
                    var conditional = AsConditional();
                    result = visitor.Visit(ref conditional.CondRef);

                    if (result is not VisitResult.Abort)
                    {
                        result = visitor.Visit(ref conditional.Op1Ref);

                        if ((result is not VisitResult.Abort) && (conditional.Op2 is not null))
                        {
                            result = visitor.Visit(ref conditional.Op2Ref);
                        }
                    }
                    break;
                }

                case GT_WASM_SELECT:
                {
                    var conditional = AsConditional();
                    result = visitor.Visit(ref conditional.Op1Ref);

                    if (result is not VisitResult.Abort)
                    {
                        result = visitor.Visit(ref conditional.Op2Ref);

                        if (result is not VisitResult.Abort)
                        {
                            result = visitor.Visit(ref conditional.CondRef);
                        }
                    }
                    break;
                }

                case GT_HWINTRINSIC when Configuration.FEATURE_HW_INTRINSICS:
                {
                    var hwintrinsic = AsHWIntrinsic();

                    foreach (ref var operand in hwintrinsic.Operands)
                    {
                        result = visitor.Visit(ref operand);

                        if (result is VisitResult.Abort)
                        {
                            break;
                        }
                    }
                    break;
                }

                case GT_ARR_ELEM:
                {
                    var arrElem = AsArrElem();
                    result = visitor.Visit(ref arrElem.ArrObjRef);

                    if (result is not VisitResult.Abort)
                    {
                        var arrInds = arrElem.ArrInds;

                        foreach (ref var arrInd in arrInds[..arrElem.ArrRank])
                        {
                            result = visitor.Visit(ref arrInd);

                            if (result is VisitResult.Abort)
                            {
                                break;
                            }
                        }
                    }
                    break;
                }

                case GT_CALL:
                {
                    var call = AsCall();
                    ref var args = ref call.Args;

                    foreach (var arg in args.EarlyArgs)
                    {
                        result = visitor.Visit(ref arg.EarlyNodeRef);

                        if (result is VisitResult.Abort)
                        {
                            break;
                        }
                    }

                    if (result != VisitResult.Abort)
                    {
                        foreach (var arg in args.LateArgs)
                        {
                            result = visitor.Visit(ref arg.LateNodeRef);

                            if (result is VisitResult.Abort)
                            {
                                break;
                            }
                        }

                        if ((result is not VisitResult.Abort) && (call.ControlExpr is not null))
                        {
                            result = visitor.Visit(ref call.ControlExprRef);
                        }
                    }
                    break;
                }

                case GT_FIELD_LIST:
                {
                    var fieldList = AsFieldList();

                    foreach (var use in fieldList.Uses)
                    {
                        result = visitor.Visit(ref use.NodeRef);

                        if (result is VisitResult.Abort)
                        {
                            break;
                        }
                    }
                    break;
                }

                default:
                {
                    unreached();
                    break;
                }
            }
        }
        return result;
    }

    private readonly struct DelegateOperandUseVisitor : IGenTreeOperandUseVisitor<DelegateOperandUseVisitor>
    {
        private readonly GenTreeUseVisitorFunc _visitor;

        public DelegateOperandUseVisitor(GenTreeUseVisitorFunc visitor)
        {
            _visitor = visitor;
        }

        public VisitResult Visit(ref GenTree use) => _visitor(ref use);
    }
}
