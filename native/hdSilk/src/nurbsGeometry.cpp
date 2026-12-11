// Copyright (c) marcschier. Licensed under the MIT License.

#include "nurbsGeometry.h"

#include <algorithm>
#include <cmath>
#include <limits>
#include <map>
#include <tuple>
#include <utility>

namespace HdSilkNurbs
{
namespace
{
struct AxisSample
{
    double parameter = 0.0;
    size_t span = 0;
};

struct ParameterPoint
{
    AxisSample u;
    AxisSample v;
};

struct Point2
{
    double x = 0.0;
    double y = 0.0;
    bool axisAlignedInterior = false;
};

struct TrimTolerance
{
    double u = 0.0;
    double v = 0.0;
    double uScale = 0.0;
    double vScale = 0.0;
};

struct TrimSegment
{
    Point2 first;
    Point2 second;
    size_t loop = 0;
    size_t edge = 0;
    double minimumX = 0.0;
    double maximumX = 0.0;
    double minimumY = 0.0;
    double maximumY = 0.0;
};

struct ScanBoundary
{
    double middleX = 0.0;
    size_t segmentIndex = 0;
    bool trim = false;
};

struct Scanline
{
    double parameter = 0.0;
    bool required = false;
    bool boundary = false;
};

struct TrimLoop
{
    std::vector<Point2> points;
    double signedArea = 0.0;
};

bool Fail(std::string* error, const char* message)
{
    if (error != nullptr)
    {
        *error = message;
    }
    return false;
}

bool AddSize(size_t left, size_t right, size_t* result)
{
    if (right > std::numeric_limits<size_t>::max() - left)
    {
        return false;
    }
    *result = left + right;
    return true;
}

bool MultiplySize(size_t left, size_t right, size_t* result)
{
    if (left != 0 && right > std::numeric_limits<size_t>::max() / left)
    {
        return false;
    }
    *result = left * right;
    return true;
}

} // namespace

bool TryAddEvaluationWork(
    size_t uOrder,
    size_t vOrder,
    size_t sampleCount,
    bool isPatch,
    size_t* totalWork)
{
    if (totalWork == nullptr || uOrder == 0 || sampleCount == 0 ||
        (isPatch && vOrder == 0))
    {
        return false;
    }

    size_t uBasisWork = 0;
    size_t perSampleWork = 0;
    if (!MultiplySize(uOrder, uOrder, &uBasisWork) ||
        (isPatch && !MultiplySize(uBasisWork, 2, &uBasisWork)) ||
        !AddSize(uBasisWork, isPatch ? 0 : uOrder, &perSampleWork))
    {
        return false;
    }
    if (isPatch)
    {
        size_t vBasisWork = 0;
        size_t controlNetWork = 0;
        if (!MultiplySize(vOrder, vOrder, &vBasisWork) ||
            !MultiplySize(vBasisWork, 2, &vBasisWork) ||
            !MultiplySize(uOrder, vOrder, &controlNetWork) ||
            !MultiplySize(controlNetWork, 4, &controlNetWork) ||
            !AddSize(perSampleWork, vBasisWork, &perSampleWork) ||
            !AddSize(perSampleWork, controlNetWork, &perSampleWork))
        {
            return false;
        }
    }

    // The squared terms bound basis and derivative recurrences; the remaining
    // terms bound rational point and partial-derivative accumulation.
    size_t additionalWork = 0;
    size_t updatedTotal = 0;
    if (!MultiplySize(perSampleWork, sampleCount, &additionalWork) ||
        !AddSize(*totalWork, additionalWork, &updatedTotal))
    {
        return false;
    }
    *totalWork = updatedTotal;
    return true;
}

namespace
{
bool IsFinite(const Point& point)
{
    return std::isfinite(point.x) && std::isfinite(point.y) &&
        std::isfinite(point.z);
}

bool ValidateWeights(
    const std::vector<double>& weights,
    size_t offset,
    size_t count)
{
    bool hasPositive = false;
    bool hasNegative = false;
    for (size_t index = offset; index < offset + count; ++index)
    {
        const double weight = weights[index];
        if (!std::isfinite(weight))
        {
            return false;
        }
        hasPositive = hasPositive || weight > 0.0;
        hasNegative = hasNegative || weight < 0.0;
    }
    return !(hasPositive && hasNegative);
}

bool ValidateAxis(
    size_t vertexCount,
    size_t order,
    const std::vector<double>& knots,
    bool hasRange,
    const Range& authoredRange,
    Range* range,
    std::string* error)
{
    size_t requiredKnots = 0;
    if (order == 0 || vertexCount < order ||
        !AddSize(vertexCount, order, &requiredKnots) ||
        knots.size() != requiredKnots)
    {
        return Fail(error, "NURBS order, vertex count, and knot count are inconsistent.");
    }
    if (!std::all_of(knots.begin(), knots.end(), [](double value) {
            return std::isfinite(value);
        }) || !std::is_sorted(knots.begin(), knots.end()))
    {
        return Fail(error, "NURBS knots must be finite and monotonically increasing.");
    }

    const size_t degree = order - 1;
    const double domainMinimum = knots[degree];
    const double domainMaximum = knots[vertexCount];
    *range = hasRange
        ? authoredRange
        : Range{domainMinimum, domainMaximum};
    if (!std::isfinite(range->minimum) || !std::isfinite(range->maximum) ||
        range->minimum < domainMinimum || range->maximum > domainMaximum ||
        !(range->minimum < range->maximum))
    {
        return Fail(error, "NURBS parameter range is outside its knot domain.");
    }
    if (!std::isfinite(domainMaximum - domainMinimum) ||
        !std::isfinite(range->maximum - range->minimum))
    {
        return Fail(error, "NURBS parameter range exceeds finite numeric limits.");
    }
    return true;
}

bool BuildAxisSamples(
    const std::vector<double>& knots,
    size_t vertexCount,
    size_t order,
    const Range& range,
    size_t maxSamples,
    std::vector<AxisSample>* samples,
    std::vector<bool>* connections,
    std::string* error)
{
    samples->clear();
    connections->clear();
    const size_t degree = order - 1;
    for (size_t span = degree; span < vertexCount; ++span)
    {
        const double start = std::max(knots[span], range.minimum);
        const double end = std::min(knots[span + 1], range.maximum);
        if (!(start < end))
        {
            continue;
        }

        const bool firstSpan = samples->empty();
        bool splitAtStart = false;
        if (!firstSpan)
        {
            const double knot = knots[span];
            const auto equalRange = std::equal_range(knots.begin(), knots.end(), knot);
            const size_t multiplicity =
                static_cast<size_t>(std::distance(equalRange.first, equalRange.second));
            splitAtStart = multiplicity >= order;
        }

        for (size_t step = 0; step <= SamplesPerKnotSpan; ++step)
        {
            if (step == 0 && !firstSpan && !splitAtStart)
            {
                continue;
            }
            const double fraction =
                static_cast<double>(step) /
                static_cast<double>(SamplesPerKnotSpan);
            if (samples->size() >= maxSamples)
            {
                return Fail(error, "NURBS tessellation exceeds its point limit.");
            }
            samples->push_back({start + (end - start) * fraction, span});
            if (samples->size() > 1)
            {
                connections->push_back(step != 0 || !splitAtStart);
            }
        }

    }

    if (samples->size() < 2 || connections->size() + 1 != samples->size())
    {
        return Fail(error, "NURBS parameter range has no complete non-zero knot span.");
    }
    return true;
}

double ScaledBasisDerivative(
    double basis,
    size_t degree,
    double scale,
    double denominator)
{
    const double value = static_cast<double>(degree) * basis;
    if (value == 0.0 || std::isinf(denominator))
    {
        return 0.0;
    }
    const double ratio = scale / denominator;
    if (std::isnormal(ratio))
    {
        return value * ratio;
    }

    int valueExponent = 0;
    int scaleExponent = 0;
    int denominatorExponent = 0;
    const double significand =
        std::frexp(value, &valueExponent) * std::frexp(scale, &scaleExponent) /
        std::frexp(denominator, &denominatorExponent);
    return std::scalbn(
        significand, valueExponent + scaleExponent - denominatorExponent);
}

bool ComputeBasis(
    const std::vector<double>& knots,
    size_t order,
    size_t span,
    double parameter,
    std::vector<double>* basis,
    std::vector<double>* derivative = nullptr,
    double derivativeScale = 1.0)
{
    const size_t degree = order - 1;
    basis->assign(order, 0.0);
    std::vector<double> left(order, 0.0);
    std::vector<double> right(order, 0.0);
    (*basis)[0] = 1.0;

    for (size_t j = 1; j <= degree; ++j)
    {
        left[j] = parameter - knots[span + 1 - j];
        right[j] = knots[span + j] - parameter;
        double saved = 0.0;
        for (size_t r = 0; r < j; ++r)
        {
            const double denominator = right[r + 1] + left[j - r];
            const double previous = (*basis)[r];
            if (denominator == 0.0)
            {
                (*basis)[r] = saved;
                saved = 0.0;
            }
            else
            {
                (*basis)[r] = saved + previous * (right[r + 1] / denominator);
                saved = previous * (left[j - r] / denominator);
            }
        }
        (*basis)[j] = saved;
    }
    if (!std::all_of(basis->begin(), basis->end(), [](double value) {
            return std::isfinite(value);
        }))
    {
        return false;
    }

    if (derivative != nullptr)
    {
        derivative->assign(order, 0.0);
        if (degree != 0)
        {
            std::vector<double> lowerBasis;
            if (!ComputeBasis(knots, order - 1, span, parameter, &lowerBasis))
            {
                return false;
            }
            const size_t firstIndex = span - degree;
            for (size_t index = 0; index < order; ++index)
            {
                const size_t knotIndex = firstIndex + index;
                if (index != 0)
                {
                    const double denominator =
                        knots[knotIndex + degree] - knots[knotIndex];
                    if (denominator != 0.0)
                    {
                        (*derivative)[index] +=
                            ScaledBasisDerivative(
                                lowerBasis[index - 1], degree, derivativeScale, denominator);
                    }
                }
                if (index < degree)
                {
                    const double denominator =
                        knots[knotIndex + degree + 1] - knots[knotIndex + 1];
                    if (denominator != 0.0)
                    {
                        (*derivative)[index] -=
                            ScaledBasisDerivative(
                                lowerBasis[index], degree, derivativeScale, denominator);
                    }
                }
            }
        }
        if (!std::all_of(derivative->begin(), derivative->end(), [](double value) {
                return std::isfinite(value);
            }))
        {
            return false;
        }
    }
    return true;
}

bool EvaluateRationalPoint(
    const std::vector<Point>& points,
    const std::vector<double>& weights,
    const std::vector<double>& uKnots,
    size_t uOrder,
    size_t uSpan,
    double u,
    const std::vector<double>* vKnots,
    size_t vOrder,
    size_t vSpan,
    double v,
    size_t vVertexCount,
    size_t pointOffset,
    Point* result,
    Point* uDerivative = nullptr,
    Point* vDerivative = nullptr,
    Point* mixedDerivative = nullptr,
    double uDerivativeScale = 1.0,
    double vDerivativeScale = 1.0)
{
    if (mixedDerivative != nullptr &&
        (uDerivative == nullptr || vDerivative == nullptr || vKnots == nullptr))
    {
        return false;
    }
    std::vector<double> uBasis;
    std::vector<double> uBasisDerivative;
    if (!ComputeBasis(
            uKnots,
            uOrder,
            uSpan,
            u,
            &uBasis,
            uDerivative == nullptr ? nullptr : &uBasisDerivative,
            uDerivativeScale))
    {
        return false;
    }

    std::vector<double> vBasis;
    std::vector<double> vBasisDerivative;
    if (vKnots != nullptr &&
        !ComputeBasis(
            *vKnots,
            vOrder,
            vSpan,
            v,
            &vBasis,
            vDerivative == nullptr ? nullptr : &vBasisDerivative,
            vDerivativeScale))
    {
        return false;
    }

    Point weighted{};
    Point weightedU{};
    Point weightedV{};
    Point weightedUV{};
    double denominator = 0.0;
    double denominatorU = 0.0;
    double denominatorV = 0.0;
    double denominatorUV = 0.0;
    double denominatorScale = 0.0;
    const size_t uStart = uSpan - (uOrder - 1);
    const size_t vStart = vKnots == nullptr ? 0 : vSpan - (vOrder - 1);
    const size_t uLimit = uBasis.size();
    const size_t vLimit = vKnots == nullptr ? 1 : vBasis.size();
    for (size_t vIndex = 0; vIndex < vLimit; ++vIndex)
    {
        for (size_t uIndex = 0; uIndex < uLimit; ++uIndex)
        {
            const size_t controlIndex = pointOffset +
                (vKnots == nullptr
                    ? uStart + uIndex
                    : (uStart + uIndex) * vVertexCount + vStart + vIndex);
            if (controlIndex >= points.size())
            {
                return false;
            }
            const double weight = weights.empty() ? 1.0 : weights[controlIndex];
            const double coefficient = uBasis[uIndex] *
                (vKnots == nullptr ? 1.0 : vBasis[vIndex]) * weight;
            weighted.x += coefficient * points[controlIndex].x;
            weighted.y += coefficient * points[controlIndex].y;
            weighted.z += coefficient * points[controlIndex].z;
            denominator += coefficient;
            denominatorScale += std::abs(coefficient);
            if (uDerivative != nullptr)
            {
                const double coefficientU = uBasisDerivative[uIndex] *
                    (vKnots == nullptr ? 1.0 : vBasis[vIndex]) * weight;
                weightedU.x += coefficientU * points[controlIndex].x;
                weightedU.y += coefficientU * points[controlIndex].y;
                weightedU.z += coefficientU * points[controlIndex].z;
                denominatorU += coefficientU;
            }
            if (vDerivative != nullptr)
            {
                const double coefficientV = uBasis[uIndex] *
                    vBasisDerivative[vIndex] * weight;
                weightedV.x += coefficientV * points[controlIndex].x;
                weightedV.y += coefficientV * points[controlIndex].y;
                weightedV.z += coefficientV * points[controlIndex].z;
                denominatorV += coefficientV;
            }
            if (mixedDerivative != nullptr)
            {
                const double coefficientUV = uBasisDerivative[uIndex] *
                    vBasisDerivative[vIndex] * weight;
                weightedUV.x += coefficientUV * points[controlIndex].x;
                weightedUV.y += coefficientUV * points[controlIndex].y;
                weightedUV.z += coefficientUV * points[controlIndex].z;
                denominatorUV += coefficientUV;
            }
        }
    }

    if (!std::isfinite(denominator) || !std::isfinite(denominatorScale) ||
        denominatorScale == 0.0 ||
        std::abs(denominator) <=
            std::numeric_limits<double>::epsilon() * 8.0 * denominatorScale)
    {
        return false;
    }
    result->x = weighted.x / denominator;
    result->y = weighted.y / denominator;
    result->z = weighted.z / denominator;
    if (!IsFinite(*result))
    {
        return false;
    }
    if (uDerivative != nullptr)
    {
        uDerivative->x = (weightedU.x - result->x * denominatorU) / denominator;
        uDerivative->y = (weightedU.y - result->y * denominatorU) / denominator;
        uDerivative->z = (weightedU.z - result->z * denominatorU) / denominator;
        if (!IsFinite(*uDerivative))
        {
            return false;
        }
    }
    if (vDerivative != nullptr)
    {
        vDerivative->x = (weightedV.x - result->x * denominatorV) / denominator;
        vDerivative->y = (weightedV.y - result->y * denominatorV) / denominator;
        vDerivative->z = (weightedV.z - result->z * denominatorV) / denominator;
        if (!IsFinite(*vDerivative))
        {
            return false;
        }
    }
    if (mixedDerivative != nullptr)
    {
        // From A = S * w: S_uv = (A_uv - S_u * w_v - S_v * w_u - S * w_uv) / w.
        mixedDerivative->x = (weightedUV.x - uDerivative->x * denominatorV -
            vDerivative->x * denominatorU - result->x * denominatorUV) /
            denominator;
        mixedDerivative->y = (weightedUV.y - uDerivative->y * denominatorV -
            vDerivative->y * denominatorU - result->y * denominatorUV) /
            denominator;
        mixedDerivative->z = (weightedUV.z - uDerivative->z * denominatorV -
            vDerivative->z * denominatorU - result->z * denominatorUV) /
            denominator;
        if (!IsFinite(*mixedDerivative))
        {
            return false;
        }
    }
    return true;
}

Point Cross(const Point& left, const Point& right)
{
    return {
        left.y * right.z - left.z * right.y,
        left.z * right.x - left.x * right.z,
        left.x * right.y - left.y * right.x};
}

double Length(const Point& value)
{
    return std::hypot(value.x, value.y, value.z);
}

bool UnitDirection(
    const Point& value,
    Point* direction,
    double* componentScale = nullptr,
    double* lengthFactor = nullptr)
{
    if (!IsFinite(value))
    {
        return false;
    }
    const double scale = std::max({
        std::abs(value.x),
        std::abs(value.y),
        std::abs(value.z)});
    if (!std::isfinite(scale))
    {
        return false;
    }
    if (scale == 0.0)
    {
        *direction = {};
        if (componentScale != nullptr)
        {
            *componentScale = 0.0;
        }
        if (lengthFactor != nullptr)
        {
            *lengthFactor = 0.0;
        }
        return true;
    }

    const Point scaled{
        value.x / scale,
        value.y / scale,
        value.z / scale};
    const double factor = Length(scaled);
    if (!std::isfinite(factor) || !(factor > 0.0))
    {
        return false;
    }
    *direction = {
        scaled.x / factor,
        scaled.y / factor,
        scaled.z / factor};
    if (componentScale != nullptr)
    {
        *componentScale = scale;
    }
    if (lengthFactor != nullptr)
    {
        *lengthFactor = factor;
    }
    return true;
}

bool CrossNormal(const Point& left, const Point& right, Point* normal)
{
    const Point cross = Cross(left, right);
    const double scale = std::max({
        std::abs(cross.x), std::abs(cross.y), std::abs(cross.z)});
    const double productScale = std::max({
        std::abs(left.y * right.z) + std::abs(left.z * right.y),
        std::abs(left.z * right.x) + std::abs(left.x * right.z),
        std::abs(left.x * right.y) + std::abs(left.y * right.x)});
    // A small cross can define a normal if cancellation does not dominate it.
    constexpr double ErrorFactor = 8.0 * std::numeric_limits<double>::epsilon();
    constexpr double MaximumRelativeError = 1.0e-3;
    const double errorBound = std::max(
        ErrorFactor * productScale,
        4.0 * std::numeric_limits<double>::denorm_min());
    if (!(scale > 0.0) ||
        errorBound / scale > MaximumRelativeError)
    {
        return false;
    }

    return UnitDirection(cross, normal);
}

// uInterior and vInterior give the direction of the patch interior from a
// sample on the first (+1) or last (-1) sampled parameter, or 0 for an interior
// sample. At a collapsed edge one first partial vanishes along the edge, so
// S_v(u0 + h) ~= h * S_uv (or S_u(v0 + h) ~= h * S_uv), and the normal tends to
// sign(h) * S_u x S_uv (or sign(h) * S_uv x S_v) from the interior side.
bool ComputePatchNormal(
    const Point& uDerivative,
    const Point& vDerivative,
    const Point& mixedDerivative,
    int uInterior,
    int vInterior,
    Point* normal)
{
    constexpr double VanishingTolerance = 1.0e-6;
    Point uDirection;
    Point vDirection;
    double uScale = 0.0;
    double vScale = 0.0;
    double uLengthFactor = 0.0;
    double vLengthFactor = 0.0;
    if (!UnitDirection(uDerivative, &uDirection, &uScale, &uLengthFactor) ||
        !UnitDirection(vDerivative, &vDirection, &vScale, &vLengthFactor))
    {
        return false;
    }

    if (CrossNormal(uDirection, vDirection, normal))
    {
        return true;
    }

    const double scale = std::max(uScale, vScale);
    if (!(scale > 0.0))
    {
        return false;
    }
    const double uRelativeLength = (uScale / scale) * uLengthFactor;
    const double vRelativeLength = (vScale / scale) * vLengthFactor;
    const bool uVanishes = uRelativeLength <= VanishingTolerance;
    const bool vVanishes = vRelativeLength <= VanishingTolerance;
    if (uVanishes == vVanishes)
    {
        return false;
    }

    Point mixedDirection;
    double mixedScale = 0.0;
    if (!UnitDirection(mixedDerivative, &mixedDirection, &mixedScale) ||
        !(mixedScale > 0.0))
    {
        return false;
    }

    Point limit;
    if (vVanishes)
    {
        if (uInterior == 0 ||
            !CrossNormal(uDirection, mixedDirection, &limit))
        {
            return false;
        }
        if (uInterior < 0)
        {
            limit = {-limit.x, -limit.y, -limit.z};
        }
    }
    else
    {
        if (vInterior == 0 ||
            !CrossNormal(mixedDirection, vDirection, &limit))
        {
            return false;
        }
        if (vInterior < 0)
        {
            limit = {-limit.x, -limit.y, -limit.z};
        }
    }
    *normal = limit;
    return true;
}
} // namespace

namespace
{
constexpr const char* WorkLimitMessage =
    "NURBS evaluation exceeds the 67,108,864-unit work limit; reduce order or sampled range.";
constexpr const char* TrimWorkLimitMessage =
    "NURBS trim validation exceeds the 67,108,864-operation work limit; reduce trim complexity.";

bool AddTrimSortWork(size_t count, size_t* totalWork, std::string* error)
{
    size_t levels = 0;
    for (size_t remaining = count;
         remaining > 1;
         remaining = remaining / 2 + remaining % 2)
    {
        ++levels;
    }

    size_t sortWork = 0;
    size_t updatedWork = 0;
    if (!MultiplySize(count, levels, &sortWork) ||
        !AddSize(*totalWork, sortWork, &updatedWork) ||
        updatedWork > MaxEvaluationWork)
    {
        return Fail(error, TrimWorkLimitMessage);
    }
    *totalWork = updatedWork;
    return true;
}

struct CurveLayout
{
    size_t vertexCount = 0;
    size_t order = 0;
    size_t pointOffset = 0;
    std::vector<double> knots;
    std::vector<AxisSample> samples;
    std::vector<bool> connections;
};

struct PatchLayout
{
    std::vector<AxisSample> uSamples;
    std::vector<bool> uConnections;
    std::vector<AxisSample> vSamples;
    std::vector<bool> vConnections;
    std::vector<ParameterPoint> samples;
    std::vector<int32_t> faceVertexCounts;
    std::vector<int32_t> faceVertexIndices;
    size_t faceCount = 0;
    size_t trimEvaluationWork = 0;
    bool trimmed = false;
};

// Every evaluated sample is charged once for the position and once for each
// retained attribute list, so the bound covers attribute evaluation as well.
bool AddChargedWork(
    size_t uOrder,
    size_t vOrder,
    size_t sampleCount,
    bool isPatch,
    size_t attributeLists,
    size_t* totalWork,
    std::string* error)
{
    size_t chargedSamples = 0;
    if (!MultiplySize(sampleCount, attributeLists + 1, &chargedSamples) ||
        !TryAddEvaluationWork(uOrder, vOrder, chargedSamples, isPatch, totalWork) ||
        *totalWork > MaxEvaluationWork)
    {
        return Fail(error, WorkLimitMessage);
    }
    return true;
}

bool HasTrimData(const PatchInput& input)
{
    return !input.trimCounts.empty() ||
        !input.trimOrders.empty() ||
        !input.trimVertexCounts.empty() ||
        !input.trimKnots.empty() ||
        !input.trimRanges.empty() ||
        !input.trimPoints.empty();
}

double AxisTolerance(const Range& range, double scale)
{
    const double coordinateScale = std::max({
        scale,
        std::abs(range.minimum),
        std::abs(range.maximum)});
    return std::max({
        scale * 1.0e-12,
        std::numeric_limits<double>::epsilon() * 16.0 * coordinateScale,
        std::numeric_limits<double>::denorm_min()});
}

TrimTolerance ParameterTolerance(const Range& uRange, const Range& vRange)
{
    const double uScale = uRange.maximum - uRange.minimum;
    const double vScale = vRange.maximum - vRange.minimum;
    return {AxisTolerance(uRange, uScale), AxisTolerance(vRange, vScale), uScale, vScale};
}

bool NearPoint2(const Point2& left, const Point2& right, const TrimTolerance& tolerance)
{
    return std::abs(left.x - right.x) <= tolerance.u &&
        std::abs(left.y - right.y) <= tolerance.v;
}

AxisSample FindAxisSample(
    const std::vector<double>& knots,
    size_t vertexCount,
    size_t order,
    double parameter,
    bool positiveDirection)
{
    const size_t degree = order - 1;
    if (parameter <= knots[degree])
    {
        return {parameter, degree};
    }
    if (parameter >= knots[vertexCount])
    {
        return {parameter, vertexCount - 1};
    }

    const auto first = std::lower_bound(
        knots.begin() + static_cast<std::ptrdiff_t>(degree),
        knots.begin() + static_cast<std::ptrdiff_t>(vertexCount + 1),
        parameter);
    if (first != knots.begin() + static_cast<std::ptrdiff_t>(vertexCount + 1) &&
        *first == parameter)
    {
        const auto last = std::upper_bound(
            first,
            knots.begin() + static_cast<std::ptrdiff_t>(vertexCount + 1),
            parameter);
        const size_t span = positiveDirection
            ? static_cast<size_t>(std::distance(knots.begin(), last) - 1)
            : static_cast<size_t>(std::distance(knots.begin(), first) - 1);
        return {parameter, std::clamp(span, degree, vertexCount - 1)};
    }

    const size_t span =
        static_cast<size_t>(std::distance(knots.begin(), first) - 1);
    return {parameter, std::clamp(span, degree, vertexCount - 1)};
}

bool ValidateHomogeneousTrimWeights(
    const std::vector<Point>& points,
    size_t offset,
    size_t count)
{
    bool hasPositive = false;
    bool hasNegative = false;
    for (size_t index = offset; index < offset + count; ++index)
    {
        const double weight = points[index].z;
        if (!IsFinite(points[index]) || weight == 0.0)
        {
            return false;
        }
        hasPositive = hasPositive || weight > 0.0;
        hasNegative = hasNegative || weight < 0.0;
    }
    return !(hasPositive && hasNegative);
}

bool EvaluateTrimCurve(
    const PatchInput& input,
    size_t pointOffset,
    size_t vertexCount,
    size_t order,
    const std::vector<double>& knots,
    const Range& authoredRange,
    const Range& uRange,
    const Range& vRange,
    const TrimTolerance& tolerance,
    size_t* evaluationWork,
    std::vector<Point2>* output,
    std::string* error)
{
    if (order < 2 ||
        vertexCount < order ||
        !ValidateHomogeneousTrimWeights(input.trimPoints, pointOffset, vertexCount))
    {
        return Fail(error, "NURBS trim curve points, weights, counts, or order are invalid.");
    }

    Range range;
    if (!ValidateAxis(
            vertexCount,
            order,
            knots,
            true,
            authoredRange,
            &range,
            error))
    {
        return false;
    }

    std::vector<AxisSample> samples;
    std::vector<bool> connections;
    if (!BuildAxisSamples(
            knots,
            vertexCount,
            order,
            range,
            MaxTrimSegments,
            &samples,
            &connections,
            error))
    {
        return false;
    }
    if (!TryAddEvaluationWork(order, 0, samples.size(), false, evaluationWork) ||
        *evaluationWork > MaxEvaluationWork)
    {
        return Fail(error, WorkLimitMessage);
    }

    double weightScale = 0.0;
    for (size_t index = pointOffset; index < pointOffset + vertexCount; ++index)
    {
        weightScale = std::max(weightScale, std::abs(input.trimPoints[index].z));
    }
    if (!(weightScale > 0.0) || !std::isfinite(weightScale))
    {
        return Fail(error, "NURBS trim curve weights are invalid.");
    }

    output->clear();
    output->reserve(samples.size());
    size_t classifiedSpan = std::numeric_limits<size_t>::max();
    bool axisAlignedSpan = false;
    for (size_t sampleIndex = 0; sampleIndex < samples.size(); ++sampleIndex)
    {
        if (order == 2 && samples[sampleIndex].span != classifiedSpan)
        {
            classifiedSpan = samples[sampleIndex].span;
            const Point& first = input.trimPoints[pointOffset + classifiedSpan - 1];
            const Point& second = input.trimPoints[pointOffset + classifiedSpan];
            const double firstU = first.x / first.z;
            const double firstV = first.y / first.z;
            const double secondU = second.x / second.z;
            const double secondV = second.y / second.z;
            // Same-sign weights keep a linear rational span between its endpoints.
            axisAlignedSpan =
                (std::isfinite(firstU) && std::isfinite(secondU) && firstU == secondU) ||
                (std::isfinite(firstV) && std::isfinite(secondV) && firstV == secondV);
        }
        Point homogeneous;
        if (!EvaluateRationalPoint(
                input.trimPoints,
                {},
                knots,
                order,
                samples[sampleIndex].span,
                samples[sampleIndex].parameter,
                nullptr,
                0,
                0,
                0.0,
                vertexCount,
                pointOffset,
                &homogeneous) ||
            std::abs(homogeneous.z) <=
                std::numeric_limits<double>::epsilon() * 8.0 * weightScale)
        {
            return Fail(error, "NURBS trim curve evaluation produced a singular point.");
        }

        Point2 parameterPoint{
            homogeneous.x / homogeneous.z,
            homogeneous.y / homogeneous.z,
            axisAlignedSpan && sampleIndex != 0 && sampleIndex + 1 < samples.size() &&
                samples[sampleIndex].span == samples[sampleIndex + 1].span};
        if (!std::isfinite(parameterPoint.x) ||
            !std::isfinite(parameterPoint.y) ||
            parameterPoint.x < uRange.minimum - tolerance.u ||
            parameterPoint.x > uRange.maximum + tolerance.u ||
            parameterPoint.y < vRange.minimum - tolerance.v ||
            parameterPoint.y > vRange.maximum + tolerance.v)
        {
            return Fail(error, "NURBS trim curve lies outside the patch parameter range.");
        }
        parameterPoint.x = std::clamp(
            parameterPoint.x, uRange.minimum, uRange.maximum);
        parameterPoint.y = std::clamp(
            parameterPoint.y, vRange.minimum, vRange.maximum);

        if (sampleIndex != 0 && !connections[sampleIndex - 1])
        {
            if (!NearPoint2(output->back(), parameterPoint, tolerance))
            {
                return Fail(error, "NURBS trim curve is discontinuous at an interior knot.");
            }
            continue;
        }
        output->push_back(parameterPoint);
    }
    return true;
}

bool BuildTrimLoops(
    const PatchInput& input,
    const Range& uRange,
    const Range& vRange,
    const TrimTolerance& tolerance,
    std::vector<TrimLoop>* loops,
    size_t* evaluationWork,
    std::string* error)
{
    loops->clear();
    *evaluationWork = 0;
    if (!HasTrimData(input))
    {
        return true;
    }
    if (input.trimCounts.empty())
    {
        return Fail(error, "NURBS trim curve arrays are inconsistent.");
    }

    size_t curveCount = 0;
    for (int32_t count : input.trimCounts)
    {
        if (count <= 0 ||
            !AddSize(curveCount, static_cast<size_t>(count), &curveCount) ||
            curveCount > MaxTrimSegments)
        {
            return Fail(error, "NURBS trim loop counts are invalid or exceed the supported limit.");
        }
    }
    if (input.trimOrders.size() != curveCount ||
        input.trimVertexCounts.size() != curveCount ||
        input.trimRanges.size() != curveCount)
    {
        return Fail(error, "NURBS trim curve arrays are inconsistent.");
    }

    size_t pointCount = 0;
    size_t knotCount = 0;
    for (size_t curve = 0; curve < curveCount; ++curve)
    {
        const int32_t vertexCount = input.trimVertexCounts[curve];
        const int32_t order = input.trimOrders[curve];
        if (vertexCount < 2 || order < 2 ||
            vertexCount < order ||
            !AddSize(pointCount, static_cast<size_t>(vertexCount), &pointCount) ||
            !AddSize(
                knotCount,
                static_cast<size_t>(vertexCount) + static_cast<size_t>(order),
                &knotCount) ||
            pointCount > MaxTrimSegments)
        {
            return Fail(error, "NURBS trim curve counts or orders are invalid.");
        }
    }
    if (pointCount != input.trimPoints.size() ||
        knotCount != input.trimKnots.size() ||
        !std::all_of(input.trimPoints.begin(), input.trimPoints.end(), IsFinite))
    {
        return Fail(error, "NURBS trim points, weights, or concatenated knots are inconsistent.");
    }

    loops->reserve(input.trimCounts.size());
    size_t curveIndex = 0;
    size_t pointOffset = 0;
    size_t knotOffset = 0;
    size_t totalSamples = 0;
    for (int32_t loopCurveCount : input.trimCounts)
    {
        TrimLoop loop;
        for (int32_t loopCurve = 0; loopCurve < loopCurveCount; ++loopCurve)
        {
            const size_t vertexCount =
                static_cast<size_t>(input.trimVertexCounts[curveIndex]);
            const size_t order =
                static_cast<size_t>(input.trimOrders[curveIndex]);
            const size_t curveKnotCount = vertexCount + order;
            std::vector<double> knots(
                input.trimKnots.begin() + static_cast<std::ptrdiff_t>(knotOffset),
                input.trimKnots.begin() +
                    static_cast<std::ptrdiff_t>(knotOffset + curveKnotCount));
            std::vector<Point2> curvePoints;
            if (!EvaluateTrimCurve(
                    input,
                    pointOffset,
                    vertexCount,
                    order,
                    knots,
                    input.trimRanges[curveIndex],
                    uRange,
                    vRange,
                    tolerance,
                    evaluationWork,
                    &curvePoints,
                    error))
            {
                return false;
            }
            if (!AddSize(totalSamples, curvePoints.size(), &totalSamples) ||
                totalSamples > MaxTrimSegments)
            {
                return Fail(error, "NURBS trim tessellation exceeds its point limit.");
            }
            if (curvePoints.size() < 2)
            {
                return Fail(error, "NURBS trim curve has no complete non-zero knot span.");
            }
            if (loop.points.empty())
            {
                loop.points = std::move(curvePoints);
            }
            else
            {
                if (!NearPoint2(loop.points.back(), curvePoints.front(), tolerance))
                {
                    return Fail(error, "NURBS trim curves in a loop must connect head-to-tail.");
                }
                loop.points.insert(
                    loop.points.end(),
                    curvePoints.begin() + 1,
                    curvePoints.end());
            }
            pointOffset += vertexCount;
            knotOffset += curveKnotCount;
            ++curveIndex;
        }
        if (loop.points.size() < 4 ||
            !NearPoint2(loop.points.back(), loop.points.front(), tolerance))
        {
            return Fail(error, "NURBS trim loops must be explicitly closed.");
        }
        loop.points.pop_back();
        loops->push_back(std::move(loop));
    }

    if (pointOffset != input.trimPoints.size() ||
        knotOffset != input.trimKnots.size())
    {
        return Fail(error, "NURBS trim points and concatenated knots are inconsistent.");
    }
    return true;
}

long double NormalizedCross2(
    const Point2& a,
    const Point2& b,
    const Point2& c,
    const TrimTolerance& tolerance)
{
    const long double bu = (static_cast<long double>(b.x) - a.x) / tolerance.uScale;
    const long double bv = (static_cast<long double>(b.y) - a.y) / tolerance.vScale;
    const long double cu = (static_cast<long double>(c.x) - a.x) / tolerance.uScale;
    const long double cv = (static_cast<long double>(c.y) - a.y) / tolerance.vScale;
    return bu * cv - bv * cu;
}

int Orientation(
    const Point2& a,
    const Point2& b,
    const Point2& c,
    const TrimTolerance& tolerance)
{
    const long double bu = (static_cast<long double>(b.x) - a.x) / tolerance.uScale;
    const long double bv = (static_cast<long double>(b.y) - a.y) / tolerance.vScale;
    const long double cu = (static_cast<long double>(c.x) - a.x) / tolerance.uScale;
    const long double cv = (static_cast<long double>(c.y) - a.y) / tolerance.vScale;
    const long double uTolerance = static_cast<long double>(tolerance.u) / tolerance.uScale;
    const long double vTolerance = static_cast<long double>(tolerance.v) / tolerance.vScale;
    const long double cross = bu * cv - bv * cu;
    const long double threshold =
        uTolerance * (std::abs(bv) + std::abs(cv)) +
        vTolerance * (std::abs(bu) + std::abs(cu)) +
        2.0L * uTolerance * vTolerance;
    return cross > threshold ? 1 : cross < -threshold ? -1 : 0;
}

bool PointOnSegment(
    const Point2& point,
    const TrimSegment& segment,
    const TrimTolerance& tolerance)
{
    return Orientation(segment.first, segment.second, point, tolerance) == 0 &&
        point.x >= segment.minimumX - tolerance.u &&
        point.x <= segment.maximumX + tolerance.u &&
        point.y >= segment.minimumY - tolerance.v &&
        point.y <= segment.maximumY + tolerance.v;
}

bool SegmentsIntersect(
    const TrimSegment& left,
    const TrimSegment& right,
    const TrimTolerance& tolerance)
{
    if (left.maximumX < right.minimumX - tolerance.u ||
        right.maximumX < left.minimumX - tolerance.u ||
        left.maximumY < right.minimumY - tolerance.v ||
        right.maximumY < left.minimumY - tolerance.v)
    {
        return false;
    }

    const int first = Orientation(
        left.first, left.second, right.first, tolerance);
    const int second = Orientation(
        left.first, left.second, right.second, tolerance);
    const int third = Orientation(
        right.first, right.second, left.first, tolerance);
    const int fourth = Orientation(
        right.first, right.second, left.second, tolerance);
    if (first * second < 0 && third * fourth < 0)
    {
        return true;
    }
    return (first == 0 && PointOnSegment(right.first, left, tolerance)) ||
        (second == 0 && PointOnSegment(right.second, left, tolerance)) ||
        (third == 0 && PointOnSegment(left.first, right, tolerance)) ||
        (fourth == 0 && PointOnSegment(left.second, right, tolerance));
}

bool PointInsideLoop(const Point2& point, const std::vector<Point2>& loop)
{
    bool inside = false;
    for (size_t edge = 0, previous = loop.size() - 1;
         edge < loop.size();
         previous = edge++)
    {
        const Point2& a = loop[edge];
        const Point2& b = loop[previous];
        if ((a.y > point.y) != (b.y > point.y))
        {
            const double fraction = (point.y - b.y) / (a.y - b.y);
            const double crossingX = b.x + fraction * (a.x - b.x);
            if (point.x < crossingX)
            {
                inside = !inside;
            }
        }
    }
    return inside;
}

bool SegmentsAreAdjacent(
    const TrimSegment& left,
    const TrimSegment& right,
    size_t edgeCount)
{
    if (left.loop != right.loop)
    {
        return false;
    }
    return left.edge + 1 == right.edge ||
        right.edge + 1 == left.edge ||
        (left.edge == 0 && right.edge + 1 == edgeCount) ||
        (right.edge == 0 && left.edge + 1 == edgeCount);
}

bool AdjacentSegmentsOverlap(
    const TrimSegment& left,
    const TrimSegment& right,
    const TrimTolerance& tolerance)
{
    Point2 shared;
    Point2 leftOther;
    Point2 rightOther;
    if (NearPoint2(left.second, right.first, tolerance))
    {
        shared = left.second;
        leftOther = left.first;
        rightOther = right.second;
    }
    else if (NearPoint2(right.second, left.first, tolerance))
    {
        shared = right.second;
        leftOther = right.first;
        rightOther = left.second;
    }
    else
    {
        return true;
    }

    if (Orientation(shared, leftOther, rightOther, tolerance) != 0)
    {
        return false;
    }
    const long double leftU =
        (static_cast<long double>(leftOther.x) - shared.x) / tolerance.uScale;
    const long double leftV =
        (static_cast<long double>(leftOther.y) - shared.y) / tolerance.vScale;
    const long double rightU =
        (static_cast<long double>(rightOther.x) - shared.x) / tolerance.uScale;
    const long double rightV =
        (static_cast<long double>(rightOther.y) - shared.y) / tolerance.vScale;
    return leftU * rightU + leftV * rightV > 0.0L;
}

TrimSegment MakeTrimSegment(
    const Point2& first,
    const Point2& second,
    size_t loop,
    size_t edge)
{
    return {
        first,
        second,
        loop,
        edge,
        std::min(first.x, second.x),
        std::max(first.x, second.x),
        std::min(first.y, second.y),
        std::max(first.y, second.y)};
}

bool ValidateTrimLoops(
    std::vector<TrimLoop>* loops,
    const TrimTolerance& tolerance,
    std::vector<TrimSegment>* segments,
    std::string* error)
{
    segments->clear();
    const long double areaTolerance = std::max(
        static_cast<long double>(tolerance.u) / tolerance.uScale,
        static_cast<long double>(tolerance.v) / tolerance.vScale);
    for (size_t loopIndex = 0; loopIndex < loops->size(); ++loopIndex)
    {
        TrimLoop& loop = (*loops)[loopIndex];
        long double twiceArea = 0.0L;
        for (size_t edge = 0; edge < loop.points.size(); ++edge)
        {
            const Point2& first = loop.points[edge];
            const Point2& second = loop.points[(edge + 1) % loop.points.size()];
            twiceArea += NormalizedCross2(loop.points.front(), first, second, tolerance);
            const long double dx = static_cast<long double>(second.x) - first.x;
            const long double dy = static_cast<long double>(second.y) - first.y;
            if (std::abs(dx) <= tolerance.u && std::abs(dy) <= tolerance.v)
            {
                return Fail(error, "NURBS trim loops must not contain zero-length edges.");
            }
            segments->push_back(MakeTrimSegment(first, second, loopIndex, edge));
        }
        loop.signedArea = static_cast<double>(twiceArea * 0.5L);
        if (!std::isfinite(loop.signedArea) ||
            std::abs(loop.signedArea) <= areaTolerance)
        {
            return Fail(error, "NURBS trim loops must enclose a non-zero area.");
        }
    }

    if (segments->size() > MaxTrimSegments)
    {
        return Fail(error, "NURBS trim tessellation exceeds its segment limit.");
    }

    size_t nestingWork = 0;
    if (loops->size() > 1 &&
        (!MultiplySize(
             loops->size() - 1,
             segments->size(),
             &nestingWork) ||
         nestingWork > MaxEvaluationWork))
    {
        return Fail(error, TrimWorkLimitMessage);
    }

    size_t intersectionWork = 0;
    if (!AddTrimSortWork(segments->size(), &intersectionWork, error))
    {
        return false;
    }
    std::vector<size_t> sorted(segments->size());
    for (size_t index = 0; index < sorted.size(); ++index)
    {
        sorted[index] = index;
    }
    std::sort(sorted.begin(), sorted.end(), [segments](size_t left, size_t right) {
        return (*segments)[left].minimumX < (*segments)[right].minimumX;
    });

    std::vector<size_t> active;
    for (size_t segmentIndex : sorted)
    {
        const TrimSegment& current = (*segments)[segmentIndex];
        active.erase(
            std::remove_if(
                active.begin(),
                active.end(),
                [segments, &current, tolerance](size_t activeIndex) {
                    return (*segments)[activeIndex].maximumX <
                        current.minimumX - tolerance.u;
                }),
            active.end());
        for (size_t activeIndex : active)
        {
            if (!AddSize(intersectionWork, 1, &intersectionWork) ||
                intersectionWork > MaxEvaluationWork)
            {
                return Fail(error, WorkLimitMessage);
            }
            const TrimSegment& previous = (*segments)[activeIndex];
            if (!SegmentsIntersect(previous, current, tolerance))
            {
                continue;
            }
            const size_t edgeCount = (*loops)[current.loop].points.size();
            if (!SegmentsAreAdjacent(previous, current, edgeCount) ||
                AdjacentSegmentsOverlap(previous, current, tolerance))
            {
                return Fail(error, "NURBS trim loops must not self-intersect or touch.");
            }
        }
        active.push_back(segmentIndex);
    }

    // Nonintersecting loop boundaries are wholly inside or outside one another.
    for (size_t index = 0; index < loops->size(); ++index)
    {
        size_t nestingDepth = 0;
        for (size_t other = 0; other < loops->size(); ++other)
        {
            if (other != index &&
                PointInsideLoop((*loops)[index].points.front(), (*loops)[other].points))
            {
                ++nestingDepth;
            }
        }
        const bool shouldBeCounterClockwise = nestingDepth % 2 == 0;
        if (((*loops)[index].signedArea > 0.0) != shouldBeCounterClockwise)
        {
            return Fail(
                error,
                "NURBS trim loop orientation must keep the odd-winding region on the left.");
        }
    }
    return true;
}

double TrimSegmentXAtY(const TrimSegment& segment, double y)
{
    const double fraction =
        (y - segment.first.y) / (segment.second.y - segment.first.y);
    return segment.first.x +
        fraction * (segment.second.x - segment.first.x);
}

double ScanBoundaryX(
    const ScanBoundary& boundary,
    double y,
    const std::vector<TrimSegment>& segments)
{
    return boundary.trim
        ? TrimSegmentXAtY(segments[boundary.segmentIndex], y)
        : boundary.middleX;
}

bool AddPatchSample(
    PatchLayout* layout,
    std::map<std::tuple<double, double, size_t, size_t>, int32_t>* sampleIndices,
    double u,
    double v,
    bool uPositiveDirection,
    bool vPositiveDirection,
    const PatchInput& input,
    int32_t* index,
    std::string* error)
{
    const AxisSample uSample = FindAxisSample(
        input.uKnots,
        static_cast<size_t>(input.uVertexCount),
        static_cast<size_t>(input.uOrder),
        u,
        uPositiveDirection);
    const AxisSample vSample = FindAxisSample(
        input.vKnots,
        static_cast<size_t>(input.vVertexCount),
        static_cast<size_t>(input.vOrder),
        v,
        vPositiveDirection);
    const auto key = std::make_tuple(u, v, uSample.span, vSample.span);
    const auto found = sampleIndices->find(key);
    if (found != sampleIndices->end())
    {
        *index = found->second;
        return true;
    }
    if (layout->samples.size() >= MaxTessellatedPoints ||
        layout->samples.size() >=
            static_cast<size_t>(std::numeric_limits<int32_t>::max()))
    {
        return Fail(error, "NURBS trimmed patch tessellation exceeds the supported point count.");
    }
    *index = static_cast<int32_t>(layout->samples.size());
    layout->samples.push_back({uSample, vSample});
    sampleIndices->emplace(key, *index);
    return true;
}

bool AddTrimCell(
    PatchLayout* layout,
    std::map<std::tuple<double, double, size_t, size_t>, int32_t>* sampleIndices,
    const ScanBoundary& left,
    const ScanBoundary& right,
    double lowY,
    double highY,
    const std::vector<TrimSegment>& segments,
    const PatchInput& input,
    double tolerance,
    std::string* error)
{
    const double leftLow = ScanBoundaryX(left, lowY, segments);
    const double rightLow = ScanBoundaryX(right, lowY, segments);
    const double leftHigh = ScanBoundaryX(left, highY, segments);
    const double rightHigh = ScanBoundaryX(right, highY, segments);
    if (!std::isfinite(leftLow) || !std::isfinite(rightLow) ||
        !std::isfinite(leftHigh) || !std::isfinite(rightHigh) ||
        leftLow > rightLow + tolerance ||
        leftHigh > rightHigh + tolerance)
    {
        return Fail(error, "NURBS trim tessellation has an invalid scanline cell.");
    }

    int32_t lowerLeft = 0;
    int32_t lowerRight = 0;
    int32_t upperRight = 0;
    int32_t upperLeft = 0;
    if (!AddPatchSample(
            layout, sampleIndices, leftLow, lowY, true, true, input, &lowerLeft, error) ||
        !AddPatchSample(
            layout, sampleIndices, rightLow, lowY, false, true, input, &lowerRight, error) ||
        !AddPatchSample(
            layout, sampleIndices, rightHigh, highY, false, false, input, &upperRight, error) ||
        !AddPatchSample(
            layout, sampleIndices, leftHigh, highY, true, false, input, &upperLeft, error))
    {
        return false;
    }

    const bool lowerCollapsed = std::abs(rightLow - leftLow) <= tolerance;
    const bool upperCollapsed = std::abs(rightHigh - leftHigh) <= tolerance;
    if (lowerCollapsed && upperCollapsed)
    {
        return true;
    }
    if (layout->faceCount >= MaxTessellatedPoints)
    {
        return Fail(error, "NURBS trimmed patch tessellation exceeds the supported face count.");
    }
    if (lowerCollapsed)
    {
        layout->faceVertexCounts.push_back(3);
        layout->faceVertexIndices.insert(
            layout->faceVertexIndices.end(),
            {lowerLeft, upperRight, upperLeft});
    }
    else if (upperCollapsed)
    {
        layout->faceVertexCounts.push_back(3);
        layout->faceVertexIndices.insert(
            layout->faceVertexIndices.end(),
            {lowerLeft, lowerRight, upperRight});
    }
    else
    {
        layout->faceVertexCounts.push_back(4);
        layout->faceVertexIndices.insert(
            layout->faceVertexIndices.end(),
            {lowerLeft, lowerRight, upperRight, upperLeft});
    }
    ++layout->faceCount;
    return true;
}

bool BuildTrimmedPatchLayout(
    const PatchInput& input,
    const Range& uRange,
    const Range& vRange,
    PatchLayout* layout,
    GeometryPlan* plan,
    std::string* error)
{
    std::vector<TrimLoop> loops;
    const TrimTolerance tolerance = ParameterTolerance(uRange, vRange);
    if (!BuildTrimLoops(
            input,
            uRange,
            vRange,
            tolerance,
            &loops,
            &layout->trimEvaluationWork,
            error))
    {
        return false;
    }
    std::vector<TrimSegment> segments;
    if (!ValidateTrimLoops(
            &loops,
            tolerance,
            &segments,
            error))
    {
        return false;
    }

    size_t arrangementWork = 0;
    const size_t trimSampleCount = segments.size();
    segments.clear();
    for (size_t loopIndex = 0; loopIndex < loops.size(); ++loopIndex)
    {
        const TrimLoop& loop = loops[loopIndex];
        if (!AddSize(arrangementWork, loop.points.size(), &arrangementWork) ||
            arrangementWork > MaxEvaluationWork)
        {
            return Fail(error, TrimWorkLimitMessage);
        }
        for (size_t edge = 0; edge < loop.points.size(); ++edge)
        {
            if (loop.points[edge].axisAlignedInterior)
            {
                continue;
            }
            size_t next = (edge + 1) % loop.points.size();
            while (next != edge && loop.points[next].axisAlignedInterior)
            {
                next = (next + 1) % loop.points.size();
            }
            if (next == edge)
            {
                return Fail(error, "NURBS trim loop has no distinct boundary segments.");
            }
            // Samples inside an axis-aligned span refine the mesh without bending its boundary.
            segments.push_back(
                MakeTrimSegment(loop.points[edge], loop.points[next], loopIndex, edge));
        }
    }

    std::vector<Scanline> yBreaks;
    yBreaks.reserve(layout->vSamples.size() + trimSampleCount);
    for (const AxisSample& sample : layout->vSamples)
    {
        yBreaks.push_back({sample.parameter, true});
    }
    for (const TrimLoop& loop : loops)
    {
        for (const Point2& point : loop.points)
        {
            yBreaks.push_back({point.y, !point.axisAlignedInterior, !point.axisAlignedInterior});
        }
    }
    if (yBreaks.size() > MaxTessellatedPoints)
    {
        return Fail(
            error,
            "NURBS trimmed patch scanline arrangement exceeds the supported point count.");
    }

    for (const TrimSegment& segment : segments)
    {
        const double deltaX = segment.second.x - segment.first.x;
        if (deltaX == 0.0)
        {
            continue;
        }
        for (const AxisSample& uSample : layout->uSamples)
        {
            if (!AddSize(arrangementWork, 1, &arrangementWork) ||
                arrangementWork > MaxEvaluationWork)
            {
                return Fail(error, WorkLimitMessage);
            }
            const double u = uSample.parameter;
            if (u <= segment.minimumX || u >= segment.maximumX)
            {
                continue;
            }
            const double fraction = (u - segment.first.x) / deltaX;
            const double y = segment.first.y +
                fraction * (segment.second.y - segment.first.y);
            if (y > segment.minimumY && y < segment.maximumY)
            {
                yBreaks.push_back({y, true});
                if (yBreaks.size() > MaxTessellatedPoints)
                {
                    return Fail(
                        error,
                        "NURBS trimmed patch scanline arrangement exceeds the supported point count.");
                }
            }
        }
    }

    if (!AddTrimSortWork(yBreaks.size(), &arrangementWork, error) ||
        !AddSize(arrangementWork, yBreaks.size(), &arrangementWork) ||
        arrangementWork > MaxEvaluationWork)
    {
        return Fail(error, TrimWorkLimitMessage);
    }
    std::sort(
        yBreaks.begin(),
        yBreaks.end(),
        [](const Scanline& left, const Scanline& right) {
            return left.parameter < right.parameter;
        });
    size_t distinctCount = 0;
    for (size_t index = 0; index < yBreaks.size(); ++index)
    {
        const Scanline current = yBreaks[index];
        if (distinctCount == 0)
        {
            yBreaks[distinctCount++] = current;
            continue;
        }
        Scanline& previous = yBreaks[distinctCount - 1];
        if (current.parameter == previous.parameter)
        {
            previous.required = previous.required || current.required;
            previous.boundary = previous.boundary || current.boundary;
        }
        else if (!(current.boundary && previous.boundary) &&
            std::nextafter(previous.parameter, std::numeric_limits<double>::infinity()) ==
                current.parameter)
        {
            // A generated row can round to an adjacent boundary or axis sample. Preserve
            // a true boundary row, but do not create an unresolvable one-ULP band.
            if (current.boundary || (!previous.boundary && current.required))
            {
                previous = current;
            }
            else
            {
                previous.required = previous.required || current.required;
            }
        }
        else
        {
            yBreaks[distinctCount++] = current;
        }
    }
    yBreaks.resize(distinctCount);
    if (yBreaks.size() < 2)
    {
        return Fail(error, "NURBS trim loops do not produce a tessellatable parameter region.");
    }

    std::map<std::tuple<double, double, size_t, size_t>, int32_t> sampleIndices;
    for (size_t band = 1; band < yBreaks.size(); ++band)
    {
        const double lowY = yBreaks[band - 1].parameter;
        const double highY = yBreaks[band].parameter;
        if (!(lowY < highY))
        {
            continue;
        }
        const double middleY = lowY + (highY - lowY) * 0.5;
        const bool hasInteriorY = lowY < middleY && middleY < highY;
        std::vector<ScanBoundary> crossings;
        for (size_t segmentIndex = 0; segmentIndex < segments.size(); ++segmentIndex)
        {
            if (!AddSize(arrangementWork, 1, &arrangementWork) ||
                arrangementWork > MaxEvaluationWork)
            {
                return Fail(error, WorkLimitMessage);
            }
            const TrimSegment& segment = segments[segmentIndex];
            const bool spansBand = hasInteriorY
                ? segment.minimumY < middleY && middleY < segment.maximumY
                : segment.minimumY <= lowY && highY <= segment.maximumY;
            if (spansBand)
            {
                double middleX;
                if (hasInteriorY)
                {
                    middleX = TrimSegmentXAtY(segment, middleY);
                }
                else
                {
                    // Adjacent doubles have no representable interior scanline.
                    const double lowX = TrimSegmentXAtY(segment, lowY);
                    const double highX = TrimSegmentXAtY(segment, highY);
                    middleX = lowX + (highX - lowX) * 0.5;
                }
                crossings.push_back({
                    middleX,
                    segmentIndex,
                    true});
            }
        }
        if (crossings.size() % 2 != 0)
        {
            return Fail(error, "NURBS trim loops produce an unbalanced scanline intersection.");
        }
        if (!AddTrimSortWork(crossings.size(), &arrangementWork, error))
        {
            return false;
        }
        std::sort(
            crossings.begin(),
            crossings.end(),
            [](const ScanBoundary& left, const ScanBoundary& right) {
                return left.middleX < right.middleX;
            });

        for (size_t crossing = 0; crossing < crossings.size(); crossing += 2)
        {
            const ScanBoundary& left = crossings[crossing];
            const ScanBoundary& right = crossings[crossing + 1];
            if (right.middleX - left.middleX <= tolerance.u)
            {
                continue;
            }
            const auto crossesColumn = [&](const ScanBoundary& boundary, double u) {
                const double lowX = ScanBoundaryX(boundary, lowY, segments);
                const double highX = ScanBoundaryX(boundary, highY, segments);
                return std::min(lowX, highX) < u && u < std::max(lowX, highX);
            };
            std::vector<double> interiorU;
            for (const AxisSample& sample : layout->uSamples)
            {
                if (!AddSize(arrangementWork, 1, &arrangementWork) ||
                    arrangementWork > MaxEvaluationWork)
                {
                    return Fail(error, WorkLimitMessage);
                }
                if (!hasInteriorY &&
                    (crossesColumn(left, sample.parameter) ||
                     crossesColumn(right, sample.parameter)))
                {
                    return Fail(
                        error,
                        "NURBS trim tessellation cannot resolve a U sample crossing between adjacent scanlines.");
                }
                if (sample.parameter > left.middleX + tolerance.u &&
                    sample.parameter < right.middleX - tolerance.u)
                {
                    interiorU.push_back(sample.parameter);
                }
            }
            if (!AddTrimSortWork(interiorU.size(), &arrangementWork, error) ||
                !AddSize(arrangementWork, interiorU.size(), &arrangementWork) ||
                arrangementWork > MaxEvaluationWork)
            {
                return Fail(error, TrimWorkLimitMessage);
            }
            std::sort(interiorU.begin(), interiorU.end());
            interiorU.erase(std::unique(interiorU.begin(), interiorU.end()), interiorU.end());

            ScanBoundary cellLeft = left;
            for (double u : interiorU)
            {
                const ScanBoundary cellRight{u, 0, false};
                if (!AddTrimCell(
                        layout,
                        &sampleIndices,
                        cellLeft,
                        cellRight,
                        lowY,
                        highY,
                        segments,
                        input,
                        tolerance.u,
                        error))
                {
                    return false;
                }
                cellLeft = cellRight;
            }
            if (!AddTrimCell(
                    layout,
                    &sampleIndices,
                    cellLeft,
                    right,
                    lowY,
                    highY,
                    segments,
                    input,
                    tolerance.u,
                    error))
            {
                return false;
            }
        }
    }

    if (layout->faceCount == 0 ||
        layout->faceVertexIndices.size() > static_cast<size_t>(
            std::numeric_limits<int32_t>::max()))
    {
        return Fail(error, "NURBS trim loops do not produce a tessellatable parameter region.");
    }
    layout->trimmed = true;
    plan->points = layout->samples.size();
    plan->elements = layout->faceCount;
    plan->runs = 0;
    return true;
}

// Planning and evaluation share each layout, so a successful plan describes
// the topology that evaluation tessellates.
bool BuildCurvesLayout(
    const CurvesInput& input,
    size_t attributeLists,
    std::vector<CurveLayout>* layouts,
    size_t* controlPointCount,
    GeometryPlan* plan,
    std::string* error)
{
    layouts->clear();
    *plan = {};
    if (attributeLists > MaxAttributeLists)
    {
        return Fail(error, "NURBS geometry has more retained vertex attribute lists than supported.");
    }
    if (input.vertexCounts.empty() ||
        input.vertexCounts.size() != input.orders.size() ||
        (!input.ranges.empty() && input.ranges.size() != input.vertexCounts.size()))
    {
        return Fail(error, "NURBS curve points, weights, orders, or ranges are inconsistent.");
    }

    size_t pointTotal = 0;
    size_t knotTotal = 0;
    for (size_t i = 0; i < input.vertexCounts.size(); ++i)
    {
        if (input.vertexCounts[i] <= 0 ||
            input.orders[i] <= 0 ||
            !AddSize(pointTotal, static_cast<size_t>(input.vertexCounts[i]), &pointTotal) ||
            !AddSize(
                knotTotal,
                static_cast<size_t>(input.vertexCounts[i]) +
                    static_cast<size_t>(input.orders[i]),
                &knotTotal))
        {
            return Fail(error, "NURBS curve control counts or orders are invalid.");
        }
    }
    if (knotTotal != input.knots.size())
    {
        return Fail(error, "NURBS curve points and concatenated knot vectors do not match.");
    }

    GeometryPlan result;
    size_t pointOffset = 0;
    size_t knotOffset = 0;
    size_t evaluationWork = 0;
    layouts->reserve(input.vertexCounts.size());
    for (size_t curve = 0; curve < input.vertexCounts.size(); ++curve)
    {
        CurveLayout layout;
        layout.vertexCount = static_cast<size_t>(input.vertexCounts[curve]);
        layout.order = static_cast<size_t>(input.orders[curve]);
        layout.pointOffset = pointOffset;
        const size_t curveKnotCount = layout.vertexCount + layout.order;
        layout.knots.assign(
            input.knots.begin() + static_cast<std::ptrdiff_t>(knotOffset),
            input.knots.begin() + static_cast<std::ptrdiff_t>(knotOffset + curveKnotCount));
        Range range;
        if (!ValidateAxis(
                layout.vertexCount,
                layout.order,
                layout.knots,
                !input.ranges.empty(),
                input.ranges.empty() ? Range{} : input.ranges[curve],
                &range,
                error) ||
            !BuildAxisSamples(
                layout.knots,
                layout.vertexCount,
                layout.order,
                range,
                MaxTessellatedPoints - result.points,
                &layout.samples,
                &layout.connections,
                error) ||
            !AddChargedWork(
                layout.order,
                0,
                layout.samples.size(),
                false,
                attributeLists,
                &evaluationWork,
                error))
        {
            return false;
        }
        size_t nextPointCount = 0;
        if (!AddSize(result.points, layout.samples.size(), &nextPointCount) ||
            nextPointCount > MaxTessellatedPoints ||
            nextPointCount >
                static_cast<size_t>(std::numeric_limits<int32_t>::max()))
        {
            return Fail(error, "NURBS curve tessellation exceeds the supported point count.");
        }
        const size_t runs = 1 + static_cast<size_t>(std::count(
            layout.connections.begin(), layout.connections.end(), false));
        result.points = nextPointCount;
        result.runs += runs;
        result.elements += layout.samples.size() - runs;
        pointOffset += layout.vertexCount;
        knotOffset += curveKnotCount;
        layouts->push_back(std::move(layout));
    }
    *controlPointCount = pointTotal;
    *plan = result;
    return true;
}

bool BuildPatchLayout(
    const PatchInput& input,
    size_t attributeLists,
    PatchLayout* layout,
    size_t* controlPointCount,
    GeometryPlan* plan,
    std::string* error)
{
    *layout = {};
    *plan = {};
    if (attributeLists > MaxAttributeLists)
    {
        return Fail(error, "NURBS geometry has more retained vertex attribute lists than supported.");
    }
    if (input.uVertexCount <= 0 || input.vVertexCount <= 0 ||
        input.uOrder <= 0 || input.vOrder <= 0)
    {
        return Fail(error, "NURBS patch points, weights, counts, or orders are invalid.");
    }
    if (!MultiplySize(
            static_cast<size_t>(input.uVertexCount),
            static_cast<size_t>(input.vVertexCount),
            controlPointCount))
    {
        return Fail(error, "NURBS patch point count does not match its control grid.");
    }

    Range uRange;
    Range vRange;
    if (!ValidateAxis(
            static_cast<size_t>(input.uVertexCount),
            static_cast<size_t>(input.uOrder),
            input.uKnots,
            input.hasURange,
            input.uRange,
            &uRange,
            error) ||
        !ValidateAxis(
            static_cast<size_t>(input.vVertexCount),
            static_cast<size_t>(input.vOrder),
            input.vKnots,
            input.hasVRange,
            input.vRange,
            &vRange,
            error))
    {
        return false;
    }

    if (!BuildAxisSamples(
            input.uKnots,
            static_cast<size_t>(input.uVertexCount),
            static_cast<size_t>(input.uOrder),
            uRange,
            MaxTessellatedPoints,
            &layout->uSamples,
            &layout->uConnections,
            error) ||
        !BuildAxisSamples(
            input.vKnots,
            static_cast<size_t>(input.vVertexCount),
            static_cast<size_t>(input.vOrder),
            vRange,
            layout->uSamples.empty()
                ? 0
                : MaxTessellatedPoints / layout->uSamples.size(),
            &layout->vSamples,
            &layout->vConnections,
            error))
    {
        return false;
    }

    if (HasTrimData(input))
    {
        if (!BuildTrimmedPatchLayout(
                input, uRange, vRange, layout, plan, error))
        {
            return false;
        }
        size_t evaluationWork = layout->trimEvaluationWork;
        if (!AddChargedWork(
                static_cast<size_t>(input.uOrder),
                static_cast<size_t>(input.vOrder),
                plan->points,
                true,
                attributeLists,
                &evaluationWork,
                error))
        {
            return false;
        }
        layout->trimEvaluationWork = evaluationWork;
        return true;
    }

    size_t sampleCount = 0;
    if (!MultiplySize(layout->uSamples.size(), layout->vSamples.size(), &sampleCount) ||
        sampleCount > MaxTessellatedPoints ||
        sampleCount > static_cast<size_t>(std::numeric_limits<int32_t>::max()))
    {
        return Fail(error, "NURBS patch tessellation exceeds the supported point count.");
    }
    size_t evaluationWork = 0;
    if (!AddChargedWork(
            static_cast<size_t>(input.uOrder),
            static_cast<size_t>(input.vOrder),
            sampleCount,
            true,
            attributeLists,
            &evaluationWork,
            error))
    {
        return false;
    }

    const size_t uFaces = static_cast<size_t>(std::count(
        layout->uConnections.begin(), layout->uConnections.end(), true));
    const size_t vFaces = static_cast<size_t>(std::count(
        layout->vConnections.begin(), layout->vConnections.end(), true));
    size_t indexCount = 0;
    if (!MultiplySize(uFaces, vFaces, &layout->faceCount) ||
        !MultiplySize(layout->faceCount, 4, &indexCount) ||
        indexCount > static_cast<size_t>(std::numeric_limits<int32_t>::max()))
    {
        return Fail(error, "NURBS patch tessellation exceeds the supported index count.");
    }
    plan->points = sampleCount;
    plan->elements = layout->faceCount;
    plan->runs = 0;
    return true;
}

bool ValidateAttributes(
    const std::vector<std::vector<Point>>& attributes,
    size_t controlPointCount,
    std::string* error)
{
    for (const std::vector<Point>& attribute : attributes)
    {
        if (attribute.size() != controlPointCount ||
            !std::all_of(attribute.begin(), attribute.end(), IsFinite))
        {
            return Fail(
                error,
                "NURBS vertex attribute values must be finite and match the control point count.");
        }
    }
    return true;
}
} // namespace

bool PlanCurves(
    const CurvesInput& input,
    size_t attributeLists,
    GeometryPlan* plan,
    std::string* error)
{
    std::vector<CurveLayout> layouts;
    size_t controlPointCount = 0;
    GeometryPlan result;
    if (!BuildCurvesLayout(input, attributeLists, &layouts, &controlPointCount, &result, error))
    {
        *plan = {};
        return false;
    }
    *plan = result;
    return true;
}

bool PlanPatch(
    const PatchInput& input,
    size_t attributeLists,
    GeometryPlan* plan,
    std::string* error)
{
    PatchLayout layout;
    size_t controlPointCount = 0;
    GeometryPlan result;
    if (!BuildPatchLayout(input, attributeLists, &layout, &controlPointCount, &result, error))
    {
        *plan = {};
        return false;
    }
    *plan = result;
    return true;
}

bool EvaluateCurves(
    const CurvesInput& input,
    CurvesOutput* output,
    std::string* error)
{
    *output = {};
    if (input.vertexCounts.empty() ||
        input.vertexCounts.size() != input.orders.size() ||
        (!input.ranges.empty() && input.ranges.size() != input.vertexCounts.size()) ||
        (!input.weights.empty() && input.weights.size() != input.points.size()) ||
        !std::all_of(input.points.begin(), input.points.end(), IsFinite))
    {
        return Fail(error, "NURBS curve points, weights, orders, or ranges are inconsistent.");
    }

    std::vector<CurveLayout> layouts;
    size_t controlPointCount = 0;
    GeometryPlan plan;
    if (!BuildCurvesLayout(
            input, input.attributes.size(), &layouts, &controlPointCount, &plan, error))
    {
        return false;
    }
    if (controlPointCount != input.points.size())
    {
        return Fail(error, "NURBS curve points and concatenated knot vectors do not match.");
    }
    if (!ValidateAttributes(input.attributes, controlPointCount, error))
    {
        return false;
    }

    CurvesOutput result;
    result.points.reserve(plan.points);
    result.vertexCounts.reserve(plan.runs);
    result.attributes.resize(input.attributes.size());
    for (std::vector<Point>& attribute : result.attributes)
    {
        attribute.reserve(plan.points);
    }
    for (const CurveLayout& layout : layouts)
    {
        if (!input.weights.empty() &&
            !ValidateWeights(input.weights, layout.pointOffset, layout.vertexCount))
        {
            return Fail(error, "NURBS curve weights must be finite and have one sign per curve.");
        }
        for (const AxisSample& sample : layout.samples)
        {
            Point evaluated;
            if (!EvaluateRationalPoint(
                    input.points,
                    input.weights,
                    layout.knots,
                    layout.order,
                    sample.span,
                    sample.parameter,
                    nullptr,
                    0,
                    0,
                    0.0,
                    layout.vertexCount,
                    layout.pointOffset,
                    &evaluated))
            {
                return Fail(error, "NURBS curve evaluation produced a singular or non-finite point.");
            }
            result.points.push_back(evaluated);
            for (size_t list = 0; list < input.attributes.size(); ++list)
            {
                Point attribute;
                if (!EvaluateRationalPoint(
                        input.attributes[list],
                        input.weights,
                        layout.knots,
                        layout.order,
                        sample.span,
                        sample.parameter,
                        nullptr,
                        0,
                        0,
                        0.0,
                        layout.vertexCount,
                        layout.pointOffset,
                        &attribute))
                {
                    return Fail(error, "NURBS curve evaluation produced a singular or non-finite point.");
                }
                result.attributes[list].push_back(attribute);
            }
        }

        size_t runStart = 0;
        for (size_t sample = 1; sample < layout.samples.size(); ++sample)
        {
            if (!layout.connections[sample - 1])
            {
                result.vertexCounts.push_back(
                    static_cast<int32_t>(sample - runStart));
                runStart = sample;
            }
        }
        result.vertexCounts.push_back(
            static_cast<int32_t>(layout.samples.size() - runStart));
    }
    *output = std::move(result);
    return true;
}

bool EvaluatePatch(
    const PatchInput& input,
    PatchOutput* output,
    std::string* error)
{
    *output = {};
    if (input.uVertexCount <= 0 || input.vVertexCount <= 0 ||
        input.uOrder <= 0 || input.vOrder <= 0 ||
        (!input.weights.empty() && input.weights.size() != input.points.size()) ||
        (!input.weights.empty() &&
            !ValidateWeights(input.weights, 0, input.weights.size())) ||
        !std::all_of(input.points.begin(), input.points.end(), IsFinite))
    {
        return Fail(error, "NURBS patch points, weights, counts, or orders are invalid.");
    }

    size_t controlPointCount = 0;
    if (!MultiplySize(
            static_cast<size_t>(input.uVertexCount),
            static_cast<size_t>(input.vVertexCount),
            &controlPointCount) ||
        controlPointCount != input.points.size())
    {
        return Fail(error, "NURBS patch point count does not match its control grid.");
    }

    PatchLayout layout;
    GeometryPlan plan;
    if (!BuildPatchLayout(
            input, input.attributes.size(), &layout, &controlPointCount, &plan, error) ||
        !ValidateAttributes(input.attributes, controlPointCount, error))
    {
        return false;
    }

    const std::vector<AxisSample>& uSamples = layout.uSamples;
    const std::vector<AxisSample>& vSamples = layout.vSamples;
    PatchOutput result;
    result.points.resize(plan.points);
    result.normals.resize(plan.points);
    result.attributes.assign(input.attributes.size(), std::vector<Point>(plan.points));

    const double uMinimum = input.hasURange
        ? input.uRange.minimum
        : input.uKnots[static_cast<size_t>(input.uOrder - 1)];
    const double uMaximum = input.hasURange
        ? input.uRange.maximum
        : input.uKnots[static_cast<size_t>(input.uVertexCount)];
    const double vMinimum = input.hasVRange
        ? input.vRange.minimum
        : input.vKnots[static_cast<size_t>(input.vOrder - 1)];
    const double vMaximum = input.hasVRange
        ? input.vRange.maximum
        : input.vKnots[static_cast<size_t>(input.vVertexCount)];
    const double uScale =
        input.uKnots[static_cast<size_t>(input.uVertexCount)] -
        input.uKnots[static_cast<size_t>(input.uOrder - 1)];
    const double vScale =
        input.vKnots[static_cast<size_t>(input.vVertexCount)] -
        input.vKnots[static_cast<size_t>(input.vOrder - 1)];

    const auto evaluateSample =
        [&](const AxisSample& uSample,
            const AxisSample& vSample,
            int uInterior,
            int vInterior,
            size_t index) {
            Point evaluated;
            Point uDerivative;
            Point vDerivative;
            Point mixedDerivative;
            if (!EvaluateRationalPoint(
                    input.points,
                    input.weights,
                    input.uKnots,
                    static_cast<size_t>(input.uOrder),
                    uSample.span,
                    uSample.parameter,
                    &input.vKnots,
                    static_cast<size_t>(input.vOrder),
                    vSample.span,
                    vSample.parameter,
                    static_cast<size_t>(input.vVertexCount),
                    0,
                    &evaluated,
                    &uDerivative,
                    &vDerivative,
                    &mixedDerivative,
                    uScale,
                    vScale))
            {
                return Fail(error, "NURBS patch evaluation produced a singular or non-finite point.");
            }
            result.points[index] = evaluated;
            Point normal;
            // Basis derivatives were scaled before accumulation to avoid intermediate overflow.
            if (!ComputePatchNormal(
                    uDerivative,
                    vDerivative,
                    mixedDerivative,
                    uInterior,
                    vInterior,
                    &normal))
            {
                return Fail(
                    error,
                    "NURBS patch normal is undefined at a degenerate point; only collapsed range-boundary edges with a unique limiting normal are supported.");
            }
            if (input.leftHanded)
            {
                normal.x = -normal.x;
                normal.y = -normal.y;
                normal.z = -normal.z;
            }
            result.normals[index] = normal;
            for (size_t list = 0; list < input.attributes.size(); ++list)
            {
                if (!EvaluateRationalPoint(
                        input.attributes[list],
                        input.weights,
                        input.uKnots,
                        static_cast<size_t>(input.uOrder),
                        uSample.span,
                        uSample.parameter,
                        &input.vKnots,
                        static_cast<size_t>(input.vOrder),
                        vSample.span,
                        vSample.parameter,
                        static_cast<size_t>(input.vVertexCount),
                        0,
                        &result.attributes[list][index]))
                {
                    return Fail(error, "NURBS patch evaluation produced a singular or non-finite point.");
                }
            }
            return true;
        };

    if (layout.trimmed)
    {
        for (size_t index = 0; index < layout.samples.size(); ++index)
        {
            const ParameterPoint& sample = layout.samples[index];
            const int uInterior = sample.u.parameter == uMinimum
                ? 1
                : sample.u.parameter == uMaximum ? -1 : 0;
            const int vInterior = sample.v.parameter == vMinimum
                ? 1
                : sample.v.parameter == vMaximum ? -1 : 0;
            if (!evaluateSample(sample.u, sample.v, uInterior, vInterior, index))
            {
                return false;
            }
        }
    }
    else
    {
        for (size_t v = 0; v < vSamples.size(); ++v)
        {
            for (size_t u = 0; u < uSamples.size(); ++u)
            {
                const size_t index = v * uSamples.size() + u;
                if (!evaluateSample(
                        uSamples[u],
                        vSamples[v],
                        u == 0 ? 1 : (u + 1 == uSamples.size() ? -1 : 0),
                        v == 0 ? 1 : (v + 1 == vSamples.size() ? -1 : 0),
                        index))
                {
                    return false;
                }
            }
        }

        result.faceVertexCounts.assign(layout.faceCount, 4);
        result.faceVertexIndices.reserve(layout.faceCount * 4);
        for (size_t v = 1; v < vSamples.size(); ++v)
        {
            if (!layout.vConnections[v - 1])
            {
                continue;
            }
            for (size_t u = 1; u < uSamples.size(); ++u)
            {
                if (!layout.uConnections[u - 1])
                {
                    continue;
                }
                const size_t lowerLeft = (v - 1) * uSamples.size() + u - 1;
                const size_t lowerRight = lowerLeft + 1;
                const size_t upperLeft = lowerLeft + uSamples.size();
                const size_t upperRight = upperLeft + 1;
                result.faceVertexIndices.push_back(static_cast<int32_t>(lowerLeft));
                result.faceVertexIndices.push_back(static_cast<int32_t>(lowerRight));
                result.faceVertexIndices.push_back(static_cast<int32_t>(upperRight));
                result.faceVertexIndices.push_back(static_cast<int32_t>(upperLeft));
            }
        }
    }

    if (layout.trimmed)
    {
        result.faceVertexCounts = layout.faceVertexCounts;
        result.faceVertexIndices = layout.faceVertexIndices;
    }

    *output = std::move(result);
    return true;
}

} // namespace HdSilkNurbs
