using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Faro.Internal;

/// <summary>
/// SIMD kernels for float vector arithmetic.
/// </summary>
/// <remarks>
/// <para>
/// Every operation has four explicit code paths — <see cref="Vector512{T}"/>,
/// <see cref="Vector256{T}"/>, <see cref="Vector128{T}"/> and a scalar path — selected at
/// runtime by hardware acceleration. The scalar path accumulates in <see langword="double"/>
/// so it doubles as the high-accuracy reference implementation the public API exposes as
/// <c>*Scalar</c> methods; the equivalence test suite drives all four paths directly.
/// </para>
/// <para>
/// Vectors are processed lane-wise in chunks of the selected width, followed by a scalar
/// remainder loop for dimensions that are not a multiple of the width. The horizontal
/// reduction sums lanes in ascending lane order.
/// </para>
/// </remarks>
internal static class VectorKernels
{
    /// <summary>Returns the inner product a·b using the widest hardware-accelerated vector path.</summary>
    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            return DotV512(a, b);
        }

        if (Vector256.IsHardwareAccelerated)
        {
            return DotV256(a, b);
        }

        if (Vector128.IsHardwareAccelerated)
        {
            return DotV128(a, b);
        }

        return DotScalar(a, b);
    }

    /// <summary>Returns the naive scalar inner product, accumulated in double precision.</summary>
    public static float DotScalar(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        RequireSameLength(a.Length, b.Length);

        double sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            sum += (double)a[i] * b[i];
        }

        return (float)sum;
    }

    /// <summary>Inner product computed with 128-bit vectors.</summary>
    public static float DotV128(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        RequireSameLength(a.Length, b.Length);

        int n = a.Length;
        int i = 0;
        const int W = 4; // Vector128<float>.Count
        var acc0 = Vector128<float>.Zero;
        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);

        if (n >= W * 4)
        {
            var acc1 = Vector128<float>.Zero;
            var acc2 = Vector128<float>.Zero;
            var acc3 = Vector128<float>.Zero;
            int unrolledEnd = n - W * 4;
            for (; i <= unrolledEnd; i += W * 4)
            {
                acc0 = Fma128(Vector128.LoadUnsafe(ref ra, (nuint)i), Vector128.LoadUnsafe(ref rb, (nuint)i), acc0);
                acc1 = Fma128(Vector128.LoadUnsafe(ref ra, (nuint)(i + W)), Vector128.LoadUnsafe(ref rb, (nuint)(i + W)), acc1);
                acc2 = Fma128(Vector128.LoadUnsafe(ref ra, (nuint)(i + W * 2)), Vector128.LoadUnsafe(ref rb, (nuint)(i + W * 2)), acc2);
                acc3 = Fma128(Vector128.LoadUnsafe(ref ra, (nuint)(i + W * 3)), Vector128.LoadUnsafe(ref rb, (nuint)(i + W * 3)), acc3);
            }

            acc0 = (acc0 + acc1) + (acc2 + acc3);
        }

        for (; i <= n - W; i += W)
        {
            acc0 = Fma128(Vector128.LoadUnsafe(ref ra, (nuint)i), Vector128.LoadUnsafe(ref rb, (nuint)i), acc0);
        }

        float sum = Vector128.Sum(acc0);
        for (; i < n; i++)
        {
            sum += Unsafe.Add(ref ra, i) * Unsafe.Add(ref rb, i);
        }

        return float.IsFinite(sum) ? sum : DotScalar(a, b);
    }

    /// <summary>Inner product computed with 256-bit vectors.</summary>
    public static float DotV256(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        RequireSameLength(a.Length, b.Length);

        int n = a.Length;
        int i = 0;
        const int W = 8; // Vector256<float>.Count
        var acc0 = Vector256<float>.Zero;
        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);

        if (n >= W * 4)
        {
            var acc1 = Vector256<float>.Zero;
            var acc2 = Vector256<float>.Zero;
            var acc3 = Vector256<float>.Zero;
            int unrolledEnd = n - W * 4;
            for (; i <= unrolledEnd; i += W * 4)
            {
                acc0 = Fma256(Vector256.LoadUnsafe(ref ra, (nuint)i), Vector256.LoadUnsafe(ref rb, (nuint)i), acc0);
                acc1 = Fma256(Vector256.LoadUnsafe(ref ra, (nuint)(i + W)), Vector256.LoadUnsafe(ref rb, (nuint)(i + W)), acc1);
                acc2 = Fma256(Vector256.LoadUnsafe(ref ra, (nuint)(i + W * 2)), Vector256.LoadUnsafe(ref rb, (nuint)(i + W * 2)), acc2);
                acc3 = Fma256(Vector256.LoadUnsafe(ref ra, (nuint)(i + W * 3)), Vector256.LoadUnsafe(ref rb, (nuint)(i + W * 3)), acc3);
            }

            acc0 = (acc0 + acc1) + (acc2 + acc3);
        }

        for (; i <= n - W; i += W)
        {
            acc0 = Fma256(Vector256.LoadUnsafe(ref ra, (nuint)i), Vector256.LoadUnsafe(ref rb, (nuint)i), acc0);
        }

        float sum = Vector256.Sum(acc0);
        for (; i < n; i++)
        {
            sum += Unsafe.Add(ref ra, i) * Unsafe.Add(ref rb, i);
        }

        return float.IsFinite(sum) ? sum : DotScalar(a, b);
    }

    /// <summary>Inner product computed with 512-bit vectors.</summary>
    public static float DotV512(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        RequireSameLength(a.Length, b.Length);

        int n = a.Length;
        int i = 0;
        const int W = 16; // Vector512<float>.Count
        var acc0 = Vector512<float>.Zero;
        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);

        if (n >= W * 4)
        {
            var acc1 = Vector512<float>.Zero;
            var acc2 = Vector512<float>.Zero;
            var acc3 = Vector512<float>.Zero;
            int unrolledEnd = n - W * 4;
            for (; i <= unrolledEnd; i += W * 4)
            {
                acc0 = Fma512(Vector512.LoadUnsafe(ref ra, (nuint)i), Vector512.LoadUnsafe(ref rb, (nuint)i), acc0);
                acc1 = Fma512(Vector512.LoadUnsafe(ref ra, (nuint)(i + W)), Vector512.LoadUnsafe(ref rb, (nuint)(i + W)), acc1);
                acc2 = Fma512(Vector512.LoadUnsafe(ref ra, (nuint)(i + W * 2)), Vector512.LoadUnsafe(ref rb, (nuint)(i + W * 2)), acc2);
                acc3 = Fma512(Vector512.LoadUnsafe(ref ra, (nuint)(i + W * 3)), Vector512.LoadUnsafe(ref rb, (nuint)(i + W * 3)), acc3);
            }

            acc0 = (acc0 + acc1) + (acc2 + acc3);
        }

        for (; i <= n - W; i += W)
        {
            acc0 = Fma512(Vector512.LoadUnsafe(ref ra, (nuint)i), Vector512.LoadUnsafe(ref rb, (nuint)i), acc0);
        }

        float sum = Vector512.Sum(acc0);
        for (; i < n; i++)
        {
            sum += Unsafe.Add(ref ra, i) * Unsafe.Add(ref rb, i);
        }

        return float.IsFinite(sum) ? sum : DotScalar(a, b);
    }

    /// <summary>Returns the sum of squared components (squared L2 norm) using the widest hardware-accelerated vector path.</summary>
    public static float SumSquares(ReadOnlySpan<float> v)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            return SumSquaresV512(v);
        }

        if (Vector256.IsHardwareAccelerated)
        {
            return SumSquaresV256(v);
        }

        if (Vector128.IsHardwareAccelerated)
        {
            return SumSquaresV128(v);
        }

        return SumSquaresScalar(v);
    }

    /// <summary>Returns the naive scalar sum of squares, accumulated in double precision.</summary>
    public static float SumSquaresScalar(ReadOnlySpan<float> v)
    {
        double sum = 0;
        for (int i = 0; i < v.Length; i++)
        {
            sum += (double)v[i] * v[i];
        }

        return (float)sum;
    }

    /// <summary>Sum of squares computed with 128-bit vectors.</summary>
    public static float SumSquaresV128(ReadOnlySpan<float> v)
    {
        int n = v.Length;
        int i = 0;
        const int W = 4;
        var acc0 = Vector128<float>.Zero;
        ref float rv = ref MemoryMarshal.GetReference(v);

        if (n >= W * 4)
        {
            var acc1 = Vector128<float>.Zero;
            var acc2 = Vector128<float>.Zero;
            var acc3 = Vector128<float>.Zero;
            int unrolledEnd = n - W * 4;
            for (; i <= unrolledEnd; i += W * 4)
            {
                var v0 = Vector128.LoadUnsafe(ref rv, (nuint)i);
                var v1 = Vector128.LoadUnsafe(ref rv, (nuint)(i + W));
                var v2 = Vector128.LoadUnsafe(ref rv, (nuint)(i + W * 2));
                var v3 = Vector128.LoadUnsafe(ref rv, (nuint)(i + W * 3));
                acc0 = Fma128(v0, v0, acc0);
                acc1 = Fma128(v1, v1, acc1);
                acc2 = Fma128(v2, v2, acc2);
                acc3 = Fma128(v3, v3, acc3);
            }

            acc0 = (acc0 + acc1) + (acc2 + acc3);
        }

        for (; i <= n - W; i += W)
        {
            var vv = Vector128.LoadUnsafe(ref rv, (nuint)i);
            acc0 = Fma128(vv, vv, acc0);
        }

        float sum = Vector128.Sum(acc0);
        for (; i < n; i++)
        {
            float x = Unsafe.Add(ref rv, i);
            sum += x * x;
        }

        return sum;
    }

    /// <summary>Sum of squares computed with 256-bit vectors.</summary>
    public static float SumSquaresV256(ReadOnlySpan<float> v)
    {
        int n = v.Length;
        int i = 0;
        const int W = 8;
        var acc0 = Vector256<float>.Zero;
        ref float rv = ref MemoryMarshal.GetReference(v);

        if (n >= W * 4)
        {
            var acc1 = Vector256<float>.Zero;
            var acc2 = Vector256<float>.Zero;
            var acc3 = Vector256<float>.Zero;
            int unrolledEnd = n - W * 4;
            for (; i <= unrolledEnd; i += W * 4)
            {
                var v0 = Vector256.LoadUnsafe(ref rv, (nuint)i);
                var v1 = Vector256.LoadUnsafe(ref rv, (nuint)(i + W));
                var v2 = Vector256.LoadUnsafe(ref rv, (nuint)(i + W * 2));
                var v3 = Vector256.LoadUnsafe(ref rv, (nuint)(i + W * 3));
                acc0 = Fma256(v0, v0, acc0);
                acc1 = Fma256(v1, v1, acc1);
                acc2 = Fma256(v2, v2, acc2);
                acc3 = Fma256(v3, v3, acc3);
            }

            acc0 = (acc0 + acc1) + (acc2 + acc3);
        }

        for (; i <= n - W; i += W)
        {
            var vv = Vector256.LoadUnsafe(ref rv, (nuint)i);
            acc0 = Fma256(vv, vv, acc0);
        }

        float sum = Vector256.Sum(acc0);
        for (; i < n; i++)
        {
            float x = Unsafe.Add(ref rv, i);
            sum += x * x;
        }

        return sum;
    }

    /// <summary>Sum of squares computed with 512-bit vectors.</summary>
    public static float SumSquaresV512(ReadOnlySpan<float> v)
    {
        int n = v.Length;
        int i = 0;
        const int W = 16;
        var acc0 = Vector512<float>.Zero;
        ref float rv = ref MemoryMarshal.GetReference(v);

        if (n >= W * 4)
        {
            var acc1 = Vector512<float>.Zero;
            var acc2 = Vector512<float>.Zero;
            var acc3 = Vector512<float>.Zero;
            int unrolledEnd = n - W * 4;
            for (; i <= unrolledEnd; i += W * 4)
            {
                var v0 = Vector512.LoadUnsafe(ref rv, (nuint)i);
                var v1 = Vector512.LoadUnsafe(ref rv, (nuint)(i + W));
                var v2 = Vector512.LoadUnsafe(ref rv, (nuint)(i + W * 2));
                var v3 = Vector512.LoadUnsafe(ref rv, (nuint)(i + W * 3));
                acc0 = Fma512(v0, v0, acc0);
                acc1 = Fma512(v1, v1, acc1);
                acc2 = Fma512(v2, v2, acc2);
                acc3 = Fma512(v3, v3, acc3);
            }

            acc0 = (acc0 + acc1) + (acc2 + acc3);
        }

        for (; i <= n - W; i += W)
        {
            var vv = Vector512.LoadUnsafe(ref rv, (nuint)i);
            acc0 = Fma512(vv, vv, acc0);
        }

        float sum = Vector512.Sum(acc0);
        for (; i < n; i++)
        {
            float x = Unsafe.Add(ref rv, i);
            sum += x * x;
        }

        return sum;
    }

    /// <summary>Returns the squared Euclidean (L2) distance using the widest hardware-accelerated vector path.</summary>
    public static float EuclideanSquared(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            return EuclideanSquaredV512(a, b);
        }

        if (Vector256.IsHardwareAccelerated)
        {
            return EuclideanSquaredV256(a, b);
        }

        if (Vector128.IsHardwareAccelerated)
        {
            return EuclideanSquaredV128(a, b);
        }

        return EuclideanSquaredScalar(a, b);
    }

    /// <summary>Returns the naive scalar squared L2 distance, accumulated in double precision.</summary>
    public static float EuclideanSquaredScalar(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        RequireSameLength(a.Length, b.Length);

        double sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            double d = (double)a[i] - b[i];
            sum += d * d;
        }

        return (float)sum;
    }

    /// <summary>Squared L2 distance computed with 128-bit vectors.</summary>
    public static float EuclideanSquaredV128(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        RequireSameLength(a.Length, b.Length);

        int n = a.Length;
        int i = 0;
        const int W = 4;
        var acc0 = Vector128<float>.Zero;
        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);

        if (n >= W * 4)
        {
            var acc1 = Vector128<float>.Zero;
            var acc2 = Vector128<float>.Zero;
            var acc3 = Vector128<float>.Zero;
            int unrolledEnd = n - W * 4;
            for (; i <= unrolledEnd; i += W * 4)
            {
                var d0 = Vector128.LoadUnsafe(ref ra, (nuint)i) - Vector128.LoadUnsafe(ref rb, (nuint)i);
                var d1 = Vector128.LoadUnsafe(ref ra, (nuint)(i + W)) - Vector128.LoadUnsafe(ref rb, (nuint)(i + W));
                var d2 = Vector128.LoadUnsafe(ref ra, (nuint)(i + W * 2)) - Vector128.LoadUnsafe(ref rb, (nuint)(i + W * 2));
                var d3 = Vector128.LoadUnsafe(ref ra, (nuint)(i + W * 3)) - Vector128.LoadUnsafe(ref rb, (nuint)(i + W * 3));
                acc0 = Fma128(d0, d0, acc0);
                acc1 = Fma128(d1, d1, acc1);
                acc2 = Fma128(d2, d2, acc2);
                acc3 = Fma128(d3, d3, acc3);
            }

            acc0 = (acc0 + acc1) + (acc2 + acc3);
        }

        for (; i <= n - W; i += W)
        {
            var d = Vector128.LoadUnsafe(ref ra, (nuint)i) - Vector128.LoadUnsafe(ref rb, (nuint)i);
            acc0 = Fma128(d, d, acc0);
        }

        float sum = Vector128.Sum(acc0);
        for (; i < n; i++)
        {
            float d = Unsafe.Add(ref ra, i) - Unsafe.Add(ref rb, i);
            sum += d * d;
        }

        return sum;
    }

    /// <summary>Squared L2 distance computed with 256-bit vectors.</summary>
    public static float EuclideanSquaredV256(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        RequireSameLength(a.Length, b.Length);

        int n = a.Length;
        int i = 0;
        const int W = 8;
        var acc0 = Vector256<float>.Zero;
        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);

        if (n >= W * 4)
        {
            var acc1 = Vector256<float>.Zero;
            var acc2 = Vector256<float>.Zero;
            var acc3 = Vector256<float>.Zero;
            int unrolledEnd = n - W * 4;
            for (; i <= unrolledEnd; i += W * 4)
            {
                var d0 = Vector256.LoadUnsafe(ref ra, (nuint)i) - Vector256.LoadUnsafe(ref rb, (nuint)i);
                var d1 = Vector256.LoadUnsafe(ref ra, (nuint)(i + W)) - Vector256.LoadUnsafe(ref rb, (nuint)(i + W));
                var d2 = Vector256.LoadUnsafe(ref ra, (nuint)(i + W * 2)) - Vector256.LoadUnsafe(ref rb, (nuint)(i + W * 2));
                var d3 = Vector256.LoadUnsafe(ref ra, (nuint)(i + W * 3)) - Vector256.LoadUnsafe(ref rb, (nuint)(i + W * 3));
                acc0 = Fma256(d0, d0, acc0);
                acc1 = Fma256(d1, d1, acc1);
                acc2 = Fma256(d2, d2, acc2);
                acc3 = Fma256(d3, d3, acc3);
            }

            acc0 = (acc0 + acc1) + (acc2 + acc3);
        }

        for (; i <= n - W; i += W)
        {
            var d = Vector256.LoadUnsafe(ref ra, (nuint)i) - Vector256.LoadUnsafe(ref rb, (nuint)i);
            acc0 = Fma256(d, d, acc0);
        }

        float sum = Vector256.Sum(acc0);
        for (; i < n; i++)
        {
            float d = Unsafe.Add(ref ra, i) - Unsafe.Add(ref rb, i);
            sum += d * d;
        }

        return sum;
    }

    /// <summary>Squared L2 distance computed with 512-bit vectors.</summary>
    public static float EuclideanSquaredV512(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        RequireSameLength(a.Length, b.Length);

        int n = a.Length;
        int i = 0;
        const int W = 16;
        var acc0 = Vector512<float>.Zero;
        ref float ra = ref MemoryMarshal.GetReference(a);
        ref float rb = ref MemoryMarshal.GetReference(b);

        if (n >= W * 4)
        {
            var acc1 = Vector512<float>.Zero;
            var acc2 = Vector512<float>.Zero;
            var acc3 = Vector512<float>.Zero;
            int unrolledEnd = n - W * 4;
            for (; i <= unrolledEnd; i += W * 4)
            {
                var d0 = Vector512.LoadUnsafe(ref ra, (nuint)i) - Vector512.LoadUnsafe(ref rb, (nuint)i);
                var d1 = Vector512.LoadUnsafe(ref ra, (nuint)(i + W)) - Vector512.LoadUnsafe(ref rb, (nuint)(i + W));
                var d2 = Vector512.LoadUnsafe(ref ra, (nuint)(i + W * 2)) - Vector512.LoadUnsafe(ref rb, (nuint)(i + W * 2));
                var d3 = Vector512.LoadUnsafe(ref ra, (nuint)(i + W * 3)) - Vector512.LoadUnsafe(ref rb, (nuint)(i + W * 3));
                acc0 = Fma512(d0, d0, acc0);
                acc1 = Fma512(d1, d1, acc1);
                acc2 = Fma512(d2, d2, acc2);
                acc3 = Fma512(d3, d3, acc3);
            }

            acc0 = (acc0 + acc1) + (acc2 + acc3);
        }

        for (; i <= n - W; i += W)
        {
            var d = Vector512.LoadUnsafe(ref ra, (nuint)i) - Vector512.LoadUnsafe(ref rb, (nuint)i);
            acc0 = Fma512(d, d, acc0);
        }

        float sum = Vector512.Sum(acc0);
        for (; i < n; i++)
        {
            float d = Unsafe.Add(ref ra, i) - Unsafe.Add(ref rb, i);
            sum += d * d;
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Fma128(Vector128<float> a, Vector128<float> b, Vector128<float> acc)
    {
        if (Fma.IsSupported)
        {
            return Fma.MultiplyAdd(a, b, acc);
        }

        if (AdvSimd.IsSupported)
        {
            return AdvSimd.FusedMultiplyAdd(acc, a, b);
        }

        return acc + (a * b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Fma256(Vector256<float> a, Vector256<float> b, Vector256<float> acc) =>
        Fma.IsSupported ? Fma.MultiplyAdd(a, b, acc) : acc + (a * b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Fma512(Vector512<float> a, Vector512<float> b, Vector512<float> acc) =>
        Avx512F.IsSupported ? Avx512F.FusedMultiplyAdd(a, b, acc) : acc + (a * b);

    /// <summary>
    /// Returns the cosine distance <c>1 - a·b/(|a||b|)</c>, in [0, 2]. A vector with zero norm
    /// is treated as orthogonal to everything (distance 1).
    /// </summary>
    public static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        RequireSameLength(a.Length, b.Length);
        float aa = SumSquares(a);
        float bb = SumSquares(b);
        float product = aa * bb;
        if (!float.IsNormal(aa) || !float.IsNormal(bb) || !float.IsNormal(product))
        {
            return Distances.CosineScalar(a, b);
        }

        float cos = Dot(a, b) / MathF.Sqrt(product);
        if (cos > 1f)
        {
            cos = 1f;
        }
        else if (cos < -1f)
        {
            cos = -1f;
        }

        return 1f - cos;
    }

    // Debug.Assert disappears in Release, but LoadUnsafe reads full vectors from raw pointers: a
    // mismatched length is a memory-safety bug even for internal callers, so validate at runtime.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RequireSameLength(int left, int right)
    {
        if (left != right)
        {
            ThrowLengthMismatch(left, right);
        }
    }

    [DoesNotReturn]
    private static void ThrowLengthMismatch(int left, int right) =>
        throw new ArgumentException($"vectors must have the same length, got {left} and {right}.");
}
