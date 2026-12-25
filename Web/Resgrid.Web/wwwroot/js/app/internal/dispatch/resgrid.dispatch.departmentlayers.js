// Department map layers on the New, Update and Archived Call maps: the layers drawn or imported (KML/KMZ) under Mapping are
// shown over the call map, so a location can be picked against the event plan or the district lines. Which ones start shown
// is the department's choice ("Layers on call maps" on the Mapping Layers page); without one a layer follows its own default
// (an event layer: while its event runs). Switching a layer on or off here lasts for this page, so every call starts from
// the same map. The layers only draw: a click on a shape still sets the call location.
//
//   resgrid.dispatch.departmentlayers.mapReady(map)
//
// Data comes from the v4 mapping API through the website's same-origin facade (/api/web-bff).
var resgrid;
(function (resgrid) {
    var dispatch;
    (function (dispatch) {
        var departmentlayers;
        (function (departmentlayers) {
            var layersUrl = '/api/web-bff/api/v4/Mapping/GetMayLayers?type=0';
            var defaultColor = '#1c84c6';

            function text(key, fallback) {
                return resgrid.dispatch && typeof resgrid.dispatch.getText === 'function' ? resgrid.dispatch.getText(key, fallback) : fallback;
            }

            function isColor(value) {
                return typeof value === 'string' && value.length > 0 && CSS.supports('color', value);
            }

            // An API from before the setting does not send IsOnForCallMaps.
            function isShown(layer) {
                return typeof layer.IsOnForCallMaps === 'boolean' ? layer.IsOnForCallMaps : !!layer.IsOnByDefault;
            }

            function colorOf(layer) {
                return isColor(layer.Color) ? layer.Color : defaultColor;
            }

            // Shapes imported from a file keep their own colors; drawn shapes use the layer's.
            function shapesOf(layer) {
                var color = colorOf(layer);
                return {
                    type: 'FeatureCollection',
                    features: layer.Data.Features.features.filter(function (feature) { return feature && feature.geometry; }).map(function (feature) {
                        var properties = feature.properties || {};
                        return { type: 'Feature', geometry: feature.geometry, properties: { name: properties.name, color: isColor(properties.color) ? properties.color : color } };
                    })
                };
            }

            function draw(map, layer) {
                return map.addGeoJson('department-layer-' + layer.Id, shapesOf(layer), { color: colorOf(layer), weight: 2, opacity: 0.8, fillOpacity: 0.12 });
            }

            function buildControl(map, layers) {
                var box = document.createElement('details');
                box.className = 'rg-department-layers';
                box.style.cssText = 'background:#fff;padding:6px;border-radius:4px;box-shadow:0 1px 4px rgba(0,0,0,.3);font-size:12px;max-width:220px;';

                var title = document.createElement('summary');
                title.textContent = text('mapLayers', 'Map layers');
                title.style.cssText = 'font-weight:600;cursor:pointer;';
                box.appendChild(title);

                var list = document.createElement('div');
                list.style.cssText = 'max-height:180px;overflow-y:auto;margin-top:4px;';
                box.appendChild(list);

                layers.forEach(function (entry) {
                    var row = document.createElement('label');
                    row.style.cssText = 'display:flex;align-items:center;gap:6px;font-weight:400;margin:2px 0;cursor:pointer;';

                    var toggle = document.createElement('input');
                    toggle.type = 'checkbox';
                    toggle.checked = !!entry.handle;
                    toggle.style.margin = '0';
                    row.appendChild(toggle);

                    var swatch = document.createElement('span');
                    swatch.style.cssText = 'flex:none;width:10px;height:10px;border-radius:2px;';
                    swatch.style.background = colorOf(entry.layer);
                    row.appendChild(swatch);

                    var name = document.createElement('span');
                    name.textContent = entry.layer.Name || '';
                    name.style.overflowWrap = 'anywhere';
                    row.appendChild(name);

                    toggle.addEventListener('change', function () {
                        if (entry.handle) {
                            entry.handle.remove();
                            entry.handle = null;
                        }
                        if (toggle.checked) {
                            entry.handle = draw(map, entry.layer);
                        }
                    });

                    list.appendChild(row);
                });

                map.addControl(box, 'top-right');
            }

            departmentlayers.mapReady = function (map) {
                return fetch(layersUrl, { credentials: 'same-origin', headers: { Accept: 'application/json' } }).then(function (response) {
                    if (!response.ok) {
                        throw new Error('GetMayLayers failed with HTTP ' + response.status);
                    }
                    return response.json();
                }).then(function (result) {
                    var layers = ((result && result.Data && result.Data.Layers) || []).filter(function (layer) {
                        return layer && layer.Id && layer.Data && layer.Data.Features && Array.isArray(layer.Data.Features.features);
                    }).map(function (layer) {
                        return { layer: layer, handle: isShown(layer) ? draw(map, layer) : null };
                    });

                    if (layers.length) {
                        buildControl(map, layers);
                    }
                }).catch(function (error) {
                    // The layers are an extra on this page: the call can be created without them.
                    console.error('Unable to load the department map layers', error);
                });
            };
        })(departmentlayers = dispatch.departmentlayers || (dispatch.departmentlayers = {}));
    })(dispatch = resgrid.dispatch || (resgrid.dispatch = {}));
})(resgrid || (resgrid = {}));
