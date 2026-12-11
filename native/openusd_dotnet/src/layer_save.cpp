// Copyright (c) marcschier. Licensed under the MIT License.

#include <memory>
#include <stdexcept>
#include <string>
#include <vector>

#include "pxr/pxr.h"
#include "pxr/usd/ar/resolver.h"
#include "pxr/usd/sdf/notice.h"
#include "pxr/base/vt/value.h"

#if defined(__clang__)
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wkeyword-macro"
#endif
#define protected public
#include "pxr/usd/sdf/layerStateDelegate.h"
#undef protected

#define private public
#include "pxr/usd/sdf/layer.h"
#undef private
#if defined(__clang__)
#pragma clang diagnostic pop
#endif

PXR_NAMESPACE_USING_DIRECTIVE

namespace OpenUsdLayerSave
{
void MarkPublishedSource(const SdfLayerHandle& layer, bool clean)
{
    if (!layer || layer->IsAnonymous())
    {
        throw std::runtime_error("A published source must be a named resident layer.");
    }
    const ArTimestamp timestamp =
        ArGetResolver().GetModificationTimestamp(
            layer->GetIdentifier(), layer->GetResolvedPath());
    if (!timestamp.IsValid())
    {
        throw std::runtime_error("The published source has no valid modification timestamp.");
    }

    if (!layer->_stateDelegate)
    {
        throw std::runtime_error("The published source has no layer state delegate.");
    }
    if (clean)
    {
        layer->_stateDelegate->_MarkCurrentStateAsClean();
    }
    else
    {
        layer->_stateDelegate->_MarkCurrentStateAsDirty();
    }
    if (layer->IsDirty() != layer->_lastDirtyState)
    {
        layer->_lastDirtyState = layer->IsDirty();
        SdfNotice::LayerDirtinessChanged().Send(layer);
    }
    if (clean)
    {
        layer->_hints = SdfLayerHints{};
        layer->_assetModificationTime = VtValue(timestamp);
        SdfNotice::LayerDidSaveLayerToFile().Send(layer);
    }
}

void AcknowledgePublishedSource(const SdfLayerHandle& layer)
{
    MarkPublishedSource(layer, true);
}

void RestoreDirtyState(const SdfLayerHandle& layer)
{
    MarkPublishedSource(layer, false);
}
}
