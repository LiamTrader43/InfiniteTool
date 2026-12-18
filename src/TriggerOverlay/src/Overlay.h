#pragma once
#include <cstdint>
#include <string>
#include <vector>
#include "SharedLayout.h"

struct ImDrawList;

namespace irtv
{
	/// Copies memory that may be gone (a level unloading, a freed object) without crashing the game.
	bool SafeCopy(void* destination, const void* source, size_t size);

	struct Vec3
	{
		float x, y, z;
	};

	/// The game's render camera for this frame.
	struct Camera
	{
		Vec3 position, forward, up, right;
		float tanHalfWidth, tanHalfHeight;
	};

	/// Trigger volumes copied from IRTV's shared memory, drawn with the camera of the frame being presented.
	class Overlay
	{
	public:
		explicit Overlay(SharedHeader* shared);

		/// Copies the volumes again if IRTV has published new ones. Cheap when nothing changed.
		void SyncVolumes();

		/// Reads the render camera from game memory; false if the address isn't set or doesn't hold one.
		bool ReadCamera(Camera& camera) const;

		void Draw(ImDrawList* drawList, float width, float height, const Camera& camera);

	private:
		struct Volume
		{
			std::vector<Vec3> bottom, top;
			std::vector<float> footprint; // x, y pairs in the local frame
			Vec3 position{}, center{}, labelAnchor{};
			float rotation[9]{};
			float zMin = 0, zMax = 0, radius = 0;
			uint32_t category = 0, index = 0;
			std::string label;
		};

		bool Contains(const Volume& volume, const Vec3& point) const;

		/// Distance from point to a BSP edge face; past is true when the point is beyond the face (outside the BSPs).
		float FaceDistance(const Volume& face, const Vec3& point, bool& past) const;

		void DrawFace(ImDrawList* drawList, float width, float height, const Camera& camera, const Volume& face, float distance, uint32_t options);

		SharedHeader* m_shared;
		const uint8_t* m_base;
		uint32_t m_sequence = 0xFFFFFFFF;
		std::vector<Volume> m_volumes;
	};
}
