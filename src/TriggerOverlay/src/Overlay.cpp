#include "Overlay.h"
#include "ScriptChecks.h"

#include <Windows.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include "../imgui/imgui.h"

namespace irtv
{
	namespace
	{
		constexpr float NearPlane = 0.05f;

		// Camera struct offsets (see Halo/Overlay/GameCamera.cs).
		constexpr size_t CameraReadSize = 0xE4 + 16;

		Vec3 operator-(Vec3 a, Vec3 b) { return { a.x - b.x, a.y - b.y, a.z - b.z }; }
		Vec3 operator+(Vec3 a, Vec3 b) { return { a.x + b.x, a.y + b.y, a.z + b.z }; }
		Vec3 operator*(Vec3 a, float s) { return { a.x * s, a.y * s, a.z * s }; }
		float Dot(Vec3 a, Vec3 b) { return (a.x * b.x) + (a.y * b.y) + (a.z * b.z); }
		float Length(Vec3 a) { return std::sqrt(Dot(a, a)); }
		Vec3 Cross(Vec3 a, Vec3 b) { return { (a.y * b.z) - (a.z * b.y), (a.z * b.x) - (a.x * b.z), (a.x * b.y) - (a.y * b.x) }; }
		Vec3 Normalize(Vec3 a) { float l = Length(a); return l > 0 ? a * (1.0f / l) : a; }
		bool Finite(Vec3 a) { return std::isfinite(a.x) && std::isfinite(a.y) && std::isfinite(a.z); }

		// Moves a colour toward white by amount (0..1), keeping its alpha.
		ImU32 Brighten(ImU32 color, float amount)
		{
			auto channel = [&](int shift)
			{
				float value = static_cast<float>((color >> shift) & 0xFF);
				return static_cast<ImU32>(value + ((255.0f - value) * amount)) << shift;
			};
			return channel(IM_COL32_R_SHIFT) | channel(IM_COL32_G_SHIFT) | channel(IM_COL32_B_SHIFT) | (color & IM_COL32_A_MASK);
		}

		Vec3 ToView(const Camera& c, Vec3 world)
		{
			Vec3 d = world - c.position;
			return { Dot(d, c.right), Dot(d, c.up), Dot(d, c.forward) };
		}

		ImVec2 Project(const Camera& c, Vec3 view, float width, float height)
		{
			return ImVec2(
				width * 0.5f * (1.0f + (view.x / (view.z * c.tanHalfWidth))),
				height * 0.5f * (1.0f - (view.y / (view.z * c.tanHalfHeight))));
		}

		// Liang-Barsky: clips the segment to the rectangle; false if it lies outside.
		bool ClipToRect(ImVec2& a, ImVec2& b, float minX, float minY, float maxX, float maxY)
		{
			float dx = b.x - a.x, dy = b.y - a.y, t0 = 0, t1 = 1;
			auto clip = [&](float p, float q)
			{
				if (p == 0)
				{
					return q >= 0;
				}
				float r = q / p;
				if (p < 0)
				{
					if (r > t1) return false;
					t0 = std::max(t0, r);
				}
				else
				{
					if (r < t0) return false;
					t1 = std::min(t1, r);
				}
				return true;
			};
			if (!clip(-dx, a.x - minX) || !clip(dx, maxX - a.x) || !clip(-dy, a.y - minY) || !clip(dy, maxY - a.y))
			{
				return false;
			}
			ImVec2 start = a;
			a = ImVec2(start.x + (t0 * dx), start.y + (t0 * dy));
			b = ImVec2(start.x + (t1 * dx), start.y + (t1 * dy));
			return true;
		}

		void DrawEdge(ImDrawList* dl, const Camera& c, Vec3 a, Vec3 b, float width, float height, ImU32 color, float thickness)
		{
			Vec3 va = ToView(c, a), vb = ToView(c, b);
			if (va.z < NearPlane && vb.z < NearPlane)
			{
				return;
			}
			// Cut the edge where it crosses the near plane so nothing behind the camera is projected.
			if (va.z < NearPlane)
			{
				va = va + (vb - va) * ((NearPlane - va.z) / (vb.z - va.z));
			}
			else if (vb.z < NearPlane)
			{
				vb = vb + (va - vb) * ((NearPlane - vb.z) / (va.z - vb.z));
			}
			ImVec2 pa = Project(c, va, width, height), pb = Project(c, vb, width, height);
			if (ClipToRect(pa, pb, -100, -100, width + 100, height + 100))
			{
				dl->AddLine(pa, pb, color, thickness);
			}
		}
	}

	bool SafeCopy(void* destination, const void* source, size_t size)
	{
		__try
		{
			memcpy(destination, source, size);
			return true;
		}
		__except (EXCEPTION_EXECUTE_HANDLER)
		{
			return false;
		}
	}

	Overlay::Overlay(SharedHeader* shared)
		: m_shared(shared), m_base(reinterpret_cast<const uint8_t*>(shared))
	{
	}

	void Overlay::SyncVolumes()
	{
		volatile uint32_t* sequence = &m_shared->dataSequence;
		uint32_t before = *sequence;
		if (before == m_sequence || (before & 1) != 0)
		{
			return; // unchanged, or IRTV is mid-write
		}
		std::atomic_thread_fence(std::memory_order_acquire);

		uint32_t count = std::min<uint32_t>(m_shared->volumeCount, MaxVolumes);
		uint32_t floatCount = std::min<uint32_t>(m_shared->floatCount, MaxFloats);
		uint32_t textBytes = std::min<uint32_t>(m_shared->textBytes, MaxTextBytes);
		const auto* records = reinterpret_cast<const VolumeRecord*>(m_base + VolumesOffset);
		const auto* floats = reinterpret_cast<const float*>(m_base + FloatsOffset);
		const auto* text = reinterpret_cast<const char*>(m_base + TextOffset);

		std::vector<Volume> volumes;
		volumes.reserve(count);
		for (uint32_t i = 0; i < count; i++)
		{
			VolumeRecord r = records[i];
			if (r.footprintCount < 3 || r.footprintOffset + (r.footprintCount * 2) > floatCount)
			{
				continue;
			}
			Volume v;
			v.position = { r.position[0], r.position[1], r.position[2] };
			memcpy(v.rotation, r.rotation, sizeof(v.rotation));
			v.zMin = r.zMin;
			v.zMax = r.zMax;
			v.center = { r.center[0], r.center[1], r.center[2] };
			v.radius = r.radius;
			v.category = r.category % CategoryCount;
			v.index = r.index;
			v.footprint.assign(floats + r.footprintOffset, floats + r.footprintOffset + (r.footprintCount * 2));
			if (r.textOffset + r.textLength <= textBytes)
			{
				v.label.assign(text + r.textOffset, r.textLength);
			}

			Vec3 ax{ r.rotation[0], r.rotation[1], r.rotation[2] };
			Vec3 ay{ r.rotation[3], r.rotation[4], r.rotation[5] };
			Vec3 az{ r.rotation[6], r.rotation[7], r.rotation[8] };
			Vec3 anchor{ 0, 0, 0 };
			for (uint32_t p = 0; p < r.footprintCount; p++)
			{
				float x = v.footprint[p * 2], y = v.footprint[(p * 2) + 1];
				Vec3 base = v.position + (ax * x) + (ay * y);
				v.bottom.push_back(base + (az * v.zMin));
				v.top.push_back(base + (az * v.zMax));
				anchor = anchor + v.top.back();
			}
			v.labelAnchor = anchor * (1.0f / r.footprintCount);
			volumes.push_back(std::move(v));
		}

		std::atomic_thread_fence(std::memory_order_acquire);
		if (*sequence != before)
		{
			return; // IRTV rewrote it while we copied; try again next frame
		}
		m_volumes.swap(volumes);
		m_sequence = before;
	}

	bool Overlay::ReadCamera(Camera& camera) const
	{
		uint64_t address = m_shared->cameraAddress;
		if (address < 0x10000)
		{
			return false;
		}
		uint8_t b[CameraReadSize];
		if (!SafeCopy(b, reinterpret_cast<const void*>(address), sizeof(b)))
		{
			return false;
		}
		auto vec = [&](size_t offset) { Vec3 v; memcpy(&v, b + offset, sizeof(v)); return v; };
		auto f32 = [&](size_t offset) { float f; memcpy(&f, b + offset, sizeof(f)); return f; };
		auto i16 = [&](size_t offset) { int16_t s; memcpy(&s, b + offset, sizeof(s)); return s; };

		Vec3 position = vec(0x00), forward = vec(0x0C), up = vec(0x18);
		auto unit = [](Vec3 v) { return Finite(v) && std::fabs(Dot(v, v) - 1.0f) < 0.04f; };
		if (!Finite(position) || !unit(forward) || !unit(up) || std::fabs(Dot(forward, up)) > 0.02f)
		{
			return false;
		}
		if (i16(0x30) != 0 || i16(0x32) != 0 || i16(0x34) < 100 || i16(0x36) < 100)
		{
			return false;
		}
		float tanW = f32(0xE4 + 4), tanH = f32(0xE4 + 12);
		if (!(tanH > 0.05f && tanH < 10.0f) || !(tanW / tanH > 0.3f && tanW / tanH < 5.0f))
		{
			return false;
		}

		camera.position = position;
		camera.forward = Normalize(forward);
		camera.up = Normalize(up);
		camera.right = Normalize(Cross(camera.forward, camera.up)); // z up, right-handed
		camera.tanHalfWidth = tanW;
		camera.tanHalfHeight = tanH;
		return true;
	}

	bool Overlay::Contains(const Volume& v, const Vec3& point) const
	{
		Vec3 d = point - v.position;
		float x = Dot(d, { v.rotation[0], v.rotation[1], v.rotation[2] });
		float y = Dot(d, { v.rotation[3], v.rotation[4], v.rotation[5] });
		float z = Dot(d, { v.rotation[6], v.rotation[7], v.rotation[8] });
		if (z < v.zMin || z > v.zMax)
		{
			return false;
		}
		bool inside = false;
		size_t n = v.footprint.size() / 2;
		for (size_t i = 0, j = n - 1; i < n; j = i++)
		{
			float ax = v.footprint[i * 2], ay = v.footprint[(i * 2) + 1];
			float bx = v.footprint[j * 2], by = v.footprint[(j * 2) + 1];
			if ((ay > y) != (by > y) && x < ((bx - ax) * (y - ay) / (by - ay)) + ax)
			{
				inside = !inside;
			}
		}
		return inside;
	}

	void Overlay::Draw(ImDrawList* dl, float width, float height, const Camera& c)
	{
		const uint32_t mask = m_shared->categoryMask;
		const float maxDistance = m_shared->maxDistance;
		const bool labels = m_shared->showLabels != 0;
		const uint32_t maxLabels = std::min<uint32_t>(m_shared->maxLabels, 200);

		// Volumes a script has tested in the last moment pulse gently: a little thicker and brighter
		// on a ~1.1 s cycle.
		const bool pulseChecked = m_shared->pulseChecked != 0;
		const uint64_t now = GetTickCount64();
		const float wave = 0.5f + (0.5f * std::sin(static_cast<float>(now % 1100) * (6.2831853f / 1100.0f)));

		struct LabelCandidate
		{
			float distance;
			const Volume* volume;
		};
		std::vector<LabelCandidate> candidates;
		uint32_t insideCount = 0;

		for (const Volume& v : m_volumes)
		{
			if ((mask & (1u << v.category)) == 0)
			{
				continue;
			}
			float distance = Length(v.center - c.position);
			if (distance - v.radius > maxDistance)
			{
				continue;
			}
			bool inside = distance <= v.radius && Contains(v, c.position);
			if (inside)
			{
				if (insideCount < 32)
				{
					m_shared->dllInside[insideCount] = v.index;
				}
				insideCount++;
			}

			ImU32 color = m_shared->categoryColors[v.category] | IM_COL32_A_MASK;
			float thickness = inside ? 3.5f : 1.5f;
			uint64_t lastCheck = pulseChecked ? LastScriptCheck(v.index) : 0;
			if (lastCheck != 0 && now - lastCheck < 600)
			{
				thickness *= 1.0f + (0.5f * wave);
				color = Brighten(color, 0.4f * wave);
			}
			size_t n = v.bottom.size();
			for (size_t i = 0; i < n; i++)
			{
				size_t j = (i + 1) % n;
				DrawEdge(dl, c, v.bottom[i], v.bottom[j], width, height, color, thickness);
				DrawEdge(dl, c, v.top[i], v.top[j], width, height, color, thickness);
				DrawEdge(dl, c, v.bottom[i], v.top[i], width, height, color, thickness);
			}

			if (labels && !v.label.empty() && ToView(c, v.center).z > NearPlane)
			{
				candidates.push_back({ distance, &v });
			}
		}
		m_shared->dllInsideCount = insideCount;

		// Nearest first; a label that would cover one already drawn is skipped.
		std::sort(candidates.begin(), candidates.end(), [](const LabelCandidate& a, const LabelCandidate& b) { return a.distance < b.distance; });
		std::vector<ImVec4> drawn; // x0, y0, x1, y1
		for (const LabelCandidate& candidate : candidates)
		{
			if (drawn.size() >= maxLabels)
			{
				break;
			}
			const Volume& v = *candidate.volume;
			Vec3 view = ToView(c, v.labelAnchor);
			if (view.z <= NearPlane)
			{
				continue;
			}
			ImVec2 at = Project(c, view, width, height);
			if (at.x < -200 || at.y < -100 || at.x > width + 200 || at.y > height + 100)
			{
				continue;
			}
			const char* begin = v.label.data();
			const char* end = begin + v.label.size();
			ImVec2 size = ImGui::CalcTextSize(begin, end);
			ImVec4 box(at.x - (size.x / 2) - 3, at.y - size.y - 4, at.x + (size.x / 2) + 3, at.y - 2);
			bool overlaps = std::any_of(drawn.begin(), drawn.end(), [&](const ImVec4& r)
				{ return box.x < r.z && r.x < box.z && box.y < r.w && r.y < box.w; });
			if (overlaps)
			{
				continue;
			}
			drawn.push_back(box);
			dl->AddRectFilled(ImVec2(box.x, box.y), ImVec2(box.z, box.w), IM_COL32(0, 0, 0, 150), 2.0f);
			dl->AddText(ImVec2(box.x + 3, box.y + 1), m_shared->categoryColors[v.category] | IM_COL32_A_MASK, begin, end);
		}
	}
}
