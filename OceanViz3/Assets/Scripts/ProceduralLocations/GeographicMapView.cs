using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.UIElements;

namespace OceanViz3
{
    /// <summary>
    /// Offline equirectangular world map. A click selects WGS84 degrees.
    /// Publicly mapped material areas are highlighted; clicks outside them are ignored.
    /// Land polygons are cartographic context, not a guarantee of usable patch data.
    /// </summary>
    public sealed class GeographicMapView : VisualElement
    {
        private readonly VisualElement landImage;
        private readonly VisualElement ink;
        private readonly List<VisualElement> gridLines = new List<VisualElement>();
        private readonly List<VisualElement> placeDots = new List<VisualElement>();
        private readonly List<PublicTerrainPlace> places = new List<PublicTerrainPlace>(PublicTerrainPlaces.Presets);
        private readonly VisualElement coverageImage;
        private readonly VisualElement selectedMarker;
        private Vector2 pointerStart;
        private Vector2 pointerLast;
        private Vector2 viewCenter;
        private float zoom = 1;
        private int activePointer = -1;
        private bool dragged;
        private bool hasSelection;
        private double latitude;
        private double longitude;
        public event Action<double, double> LocationSelected;
        public event Action OutsideCoverageClicked;

        public GeographicMapView()
        {
            name = "CoordinatePickerMap";
            focusable = true;
            style.flexGrow = 1;
            style.minHeight = 0;
            Texture2D image = Resources.Load<Texture2D>("Maps/WorldLand");
            Debug.Assert(image != null, "The coordinate picker requires its bundled map image.");
            if (image == null) throw new InvalidDataException("The bundled world map is missing.");
            landImage = new VisualElement { pickingMode = PickingMode.Ignore, usageHints = UsageHints.DynamicTransform };
            landImage.style.position = Position.Absolute;
            landImage.style.width = 3600;
            landImage.style.height = 1800;
            landImage.style.transformOrigin = new TransformOrigin(Length.Percent(0), Length.Percent(0), 0);
            landImage.style.backgroundImage = new StyleBackground(image);
            Add(landImage);
            VisualElement shade = new VisualElement { pickingMode = PickingMode.Ignore };
            shade.style.position = Position.Absolute;
            shade.style.left = 0; shade.style.right = 0; shade.style.top = 0; shade.style.bottom = 0;
            shade.style.backgroundColor = new Color(0.02f, 0.04f, 0.07f, 0.55f);
            Add(shade);
            coverageImage = new VisualElement { pickingMode = PickingMode.Ignore };
            coverageImage.style.position = Position.Absolute;
            coverageImage.style.backgroundImage = new StyleBackground(PublicTerrainCoverage.Image);
            Add(coverageImage);
            ink = new VisualElement { pickingMode = PickingMode.Ignore };
            ink.style.position = Position.Absolute;
            ink.style.left = 0; ink.style.right = 0; ink.style.top = 0; ink.style.bottom = 0;
            Add(ink);
            for (int i = 0; i < 64; i++)
            {
                VisualElement line = new VisualElement { pickingMode = PickingMode.Ignore };
                line.style.position = Position.Absolute;
                line.style.backgroundColor = (Color)new Color32(137, 173, 199, 35);
                ink.Add(line);
                gridLines.Add(line);
            }
            selectedMarker = new VisualElement { pickingMode = PickingMode.Ignore };
            selectedMarker.style.position = Position.Absolute;
            selectedMarker.style.width = 30; selectedMarker.style.height = 30;
            VisualElement outline = Dot(18, new Color32(22, 28, 36, 255));
            outline.style.left = 6; outline.style.top = 6;
            selectedMarker.Add(outline);
            VisualElement dot = Dot(12, new Color32(255, 203, 92, 255));
            dot.style.left = 9; dot.style.top = 9;
            selectedMarker.Add(dot);
            for (int i = 0; i < 2; i++)
            {
                VisualElement cross = new VisualElement { pickingMode = PickingMode.Ignore };
                cross.style.position = Position.Absolute;
                cross.style.backgroundColor = (Color)new Color32(255, 224, 156, 255);
                cross.style.width = 30; cross.style.height = 1;
                cross.style.left = 0; cross.style.top = 14.5f;
                if (i == 1) { cross.style.width = 1; cross.style.height = 30; cross.style.left = 14.5f; cross.style.top = 0; }
                selectedMarker.Add(cross);
            }
            ink.Add(selectedMarker);
            RegisterCallback<GeometryChangedEvent>(_ => Refresh());
            RegisterCallback<PointerDownEvent>(PointerDown);
            RegisterCallback<PointerMoveEvent>(PointerMove);
            RegisterCallback<PointerUpEvent>(PointerUp);
            RegisterCallback<WheelEvent>(evt => { ZoomAt(Mathf.Pow(1.25f, -evt.delta.y), evt.localMousePosition); evt.StopPropagation(); });
            RegisterCallback<PointerCancelEvent>(_ => ReleasePointer());
            RegisterCallback<PointerCaptureOutEvent>(_ => activePointer = -1);
            RegisterCallback<DetachFromPanelEvent>(_ => ReleasePointer());
            foreach (PublicTerrainPlace place in places)
            {
                VisualElement placeDot = Dot(5, new Color32(175, 204, 211, 255));
                ink.Add(placeDot);
                placeDots.Add(placeDot);
            }
        }

        public void Open(double initialLatitude, double initialLongitude)
        {
            ReleasePointer();
            hasSelection = PublicTerrainCoverage.HasMappedMaterial(initialLatitude, initialLongitude);
            latitude = initialLatitude;
            longitude = initialLongitude;
            Refresh();
        }

        private float Scale => Mathf.Max(0.001f, Mathf.Min(contentRect.width / 360, contentRect.height / 180)) * zoom;
        private Vector2 Project(float lon, float lat) => contentRect.center + new Vector2(lon - viewCenter.x, viewCenter.y - lat) * Scale;
        private Vector2 Coordinates(Vector2 point) => viewCenter + new Vector2(point.x - contentRect.center.x, contentRect.center.y - point.y) / Scale;

        public void ZoomIn() { ZoomAt(2, contentRect.center); }
        public void ZoomOut() { ZoomAt(0.5f, contentRect.center); }
        public void WorldView() { zoom = 1; viewCenter = Vector2.zero; Refresh(); }
        public void SelectedView()
        {
            if (!hasSelection) { WorldView(); return; }
            viewCenter = new Vector2((float)longitude, (float)latitude);
            zoom = 128;
            ClampView();
            Refresh();
        }

        private void ZoomAt(float factor, Vector2 point)
        {
            Vector2 anchored = Coordinates(point);
            zoom = Mathf.Clamp(zoom * factor, 1, 2048);
            viewCenter += anchored - Coordinates(point);
            ClampView();
            Refresh();
        }

        private void ClampView()
        {
            float halfWidth = Mathf.Min(180, contentRect.width / (2 * Scale));
            float halfHeight = Mathf.Min(90, contentRect.height / (2 * Scale));
            viewCenter.x = Mathf.Clamp(viewCenter.x, -180 + halfWidth, 180 - halfWidth);
            viewCenter.y = Mathf.Clamp(viewCenter.y, -90 + halfHeight, 90 - halfHeight);
        }

        private void Refresh()
        {
            for (int i = 0; i < placeDots.Count; i++)
            {
                PublicTerrainPlace place = places[i];
                PositionMarker(placeDots[i], Project((float)place.longitude, (float)place.latitude), 2.5f);
            }
            Vector2 corner = Project(-180, 90);
            float imageScale = Scale / 10;
            landImage.style.translate = new Translate(corner.x, corner.y, 0);
            landImage.style.scale = new Scale(new Vector3(imageScale, imageScale, 1));
            Vector2 regionTopLeft = Project((float)PublicTerrainCoverage.West, (float)PublicTerrainCoverage.North);
            Vector2 regionBottomRight = Project((float)PublicTerrainCoverage.East, (float)PublicTerrainCoverage.South);
            PlaceRectangle(coverageImage, regionTopLeft.x, regionTopLeft.y, regionBottomRight.x, regionBottomRight.y);
            UpdateGrid();
            selectedMarker.style.display = DisplayStyle.None;
            if (hasSelection) PositionMarker(selectedMarker, Project((float)longitude, (float)latitude), 15);
            selectedMarker.BringToFront();
        }

        private void PointerDown(PointerDownEvent evt)
        {
            if (evt.button != 0 || activePointer >= 0) return;
            Focus();
            activePointer = evt.pointerId;
            pointerStart = evt.localPosition;
            pointerLast = evt.localPosition;
            dragged = false;
            this.CapturePointer(activePointer);
            evt.StopPropagation();
        }

        private void PointerMove(PointerMoveEvent evt)
        {
            if (evt.pointerId != activePointer) return;
            Vector2 delta = (Vector2)evt.localPosition - pointerStart;
            if (delta.sqrMagnitude > 16) dragged = true;
            if (dragged)
            {
                Vector2 movement = (Vector2)evt.localPosition - pointerLast;
                viewCenter += new Vector2(-movement.x, movement.y) / Scale;
                ClampView();
                Refresh();
            }
            pointerLast = evt.localPosition;
            evt.StopPropagation();
        }

        private void PointerUp(PointerUpEvent evt)
        {
            if (evt.pointerId != activePointer || evt.button != 0) return;
            Vector2 point = evt.localPosition;
            bool click = !dragged && ((Vector2)evt.localPosition - pointerStart).sqrMagnitude <= 16 && contentRect.Contains(point);
            ReleasePointer();
            if (click)
            {
                Vector2 coordinate = Coordinates(point);
                if (PublicTerrainCoordinates.IsValid(coordinate.y, coordinate.x))
                {
                    if (PublicTerrainCoverage.HasMappedMaterial(coordinate.y, coordinate.x))
                    {
                        latitude = coordinate.y;
                        longitude = coordinate.x;
                        hasSelection = true;
                        Debug.Assert(LocationSelected != null, "The coordinate map requires a selection handler.");
                        LocationSelected(latitude, longitude);
                        Refresh();
                    }
                    else
                    {
                        Debug.Assert(OutsideCoverageClicked != null, "The coordinate map requires an unavailable-region handler.");
                        OutsideCoverageClicked();
                    }
                }
            }
            evt.StopPropagation();
        }

        private void ReleasePointer()
        {
            if (activePointer < 0) return;
            int pointer = activePointer;
            activePointer = -1;
            if (this.HasPointerCapture(pointer)) this.ReleasePointer(pointer);
        }

        private static void PlaceRectangle(VisualElement element, float left, float top, float right, float bottom)
        {
            element.style.left = left; element.style.top = top;
            element.style.width = Mathf.Max(0, right - left);
            element.style.height = Mathf.Max(0, bottom - top);
        }

        private static VisualElement Dot(float size, Color color)
        {
            VisualElement dot = new VisualElement { pickingMode = PickingMode.Ignore };
            dot.style.position = Position.Absolute;
            dot.style.width = size; dot.style.height = size;
            dot.style.backgroundColor = color;
            dot.style.borderTopLeftRadius = size; dot.style.borderTopRightRadius = size;
            dot.style.borderBottomLeftRadius = size; dot.style.borderBottomRightRadius = size;
            return dot;
        }

        private void PositionMarker(VisualElement marker, Vector2 point, float offset)
        {
            marker.style.display = DisplayStyle.None;
            if (contentRect.Contains(point)) marker.style.display = DisplayStyle.Flex;
            marker.style.left = point.x - offset;
            marker.style.top = point.y - offset;
        }

        private void UpdateGrid()
        {
            float targetStep = 80 / Scale;
            float[] steps = { 0.01f, 0.05f, 0.1f, 0.5f, 1, 5, 10, 30, 90 };
            float step = 90;
            foreach (float candidate in steps) if (candidate >= targetStep) { step = candidate; break; }
            Vector2 minimum = Coordinates(new Vector2(0, contentRect.height));
            Vector2 maximum = Coordinates(new Vector2(contentRect.width, 0));
            int index = 0;
            for (float x = Mathf.Ceil(Mathf.Max(-180, minimum.x) / step) * step; x <= Mathf.Min(180, maximum.x); x += step)
                GridLine(index++, Project(x, Mathf.Min(90, maximum.y)), Project(x, Mathf.Max(-90, minimum.y)));
            for (float y = Mathf.Ceil(Mathf.Max(-90, minimum.y) / step) * step; y <= Mathf.Min(90, maximum.y); y += step)
                GridLine(index++, Project(Mathf.Max(-180, minimum.x), y), Project(Mathf.Min(180, maximum.x), y));
            for (; index < gridLines.Count; index++) gridLines[index].style.display = DisplayStyle.None;
        }

        private void GridLine(int index, Vector2 from, Vector2 to)
        {
            Debug.Assert(index < gridLines.Count, "The map grid exceeded its reserved line elements.");
            VisualElement line = gridLines[index];
            line.style.display = DisplayStyle.Flex;
            line.style.left = Mathf.Min(from.x, to.x); line.style.top = Mathf.Min(from.y, to.y);
            line.style.width = Mathf.Max(1, Mathf.Abs(to.x - from.x));
            line.style.height = Mathf.Max(1, Mathf.Abs(to.y - from.y));
        }
    }
}
